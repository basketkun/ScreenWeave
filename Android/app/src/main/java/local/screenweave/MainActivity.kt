package local.screenweave

import android.Manifest
import android.app.NotificationManager
import android.content.*
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.*
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.*
import androidx.core.content.FileProvider
import java.io.File

class MainActivity:ComponentActivity(){
    internal var companionLink:CompanionLink?=null
    internal var page by mutableIntStateOf(0)
    internal var tvDetails by mutableStateOf(false)
    internal var foreground by mutableStateOf(false)
    internal var askAccess by mutableStateOf(false)
    internal var returnedWithoutAccess by mutableStateOf(false)
    private val setup by lazy { getSharedPreferences("welcome",MODE_PRIVATE) }
    private var openedSettings=false
    private var startAfterAccess=false
    private var pairOnFirstStart by mutableStateOf(false)
    private fun needsSetup()=!Hub.access && !setup.getBoolean("accessExplained",false)
    internal fun finishAccess(startSharing:Boolean){
        setup.edit().putBoolean("accessExplained",true).apply()
        askAccess=false
        openedSettings=false
        if(startSharing && startAfterAccess && !Hub.running){
            pairOnFirstStart=!BuildConfig.TELEVISION
            startDesk()
        }
        startAfterAccess=false
    }
    internal var pair by mutableStateOf(false)
    internal var chooseSend by mutableStateOf(false)
    internal var inbox by mutableStateOf("")
    internal var showNumber by mutableStateOf("")
    internal var focusPad by mutableStateOf(false)
    internal var selected by mutableStateOf("")
    internal var inboxVersion by mutableIntStateOf(0)
    private val permission=registerForActivityResult(ActivityResultContracts.RequestPermission()){startDesk()}
    private val folder=registerForActivityResult(ActivityResultContracts.OpenDocumentTree()){u->
        if(u!=null)runCatching{
            contentResolver.takePersistableUriPermission(u,Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            Hub.active?.clipboard?.setInbox(u);inbox=u.toString()
        }.onFailure{Hub.note("文件夹不可写或没有长期访问授权")}
    }
    private val picker=registerForActivityResult(ActivityResultContracts.OpenMultipleDocuments()){uris->
        picked(uris,false)
    }
    private val treePicker=registerForActivityResult(ActivityResultContracts.OpenDocumentTree()){uri->
        picked(listOfNotNull(uri),true)
    }
    private fun picked(uris:List<Uri>,tree:Boolean){
        val request=Hub.pendingShare;Hub.pendingShare=null
        if(uris.isEmpty())return
        if(request==null||request.first!=Hub.handle){
            Hub.note("设备状态已变化，请重新选文件")
            return
        }
        val (_,id,route)=request
        Hub.sendPicked(id,uris,route.first,route.second,tree)
    }
    override fun onCreate(savedInstanceState:Bundle?){
        super.onCreate(savedInstanceState)
        if(Build.VERSION.SDK_INT>=33 && packageManager.hasSystemFeature(PackageManager.FEATURE_COMPANION_DEVICE_SETUP)){
            companionLink=runCatching{CompanionLink(this)}.getOrNull()
        }
        Hub.activity=this;inbox=getSharedPreferences("sw-inbox",MODE_PRIVATE).getString("folder",null)?:""
        askAccess=needsSetup()
        val existing=File(filesDir,"desk/desk-v1.json").exists()||
            getSharedPreferences("continuity",MODE_PRIVATE).contains("resumeOnOpen")
        startAfterAccess=savedInstanceState?.getBoolean("firstStart")?:(!existing && intent.action==Intent.ACTION_MAIN)
        openedSettings=savedInstanceState?.getBoolean("openedAccess")==true
        setContent{
            LaunchedEffect(Hub.access,foreground){
                if(foreground&&Hub.access){
                    if(askAccess||startAfterAccess)finishAccess(true)
                    else if(!setup.getBoolean("accessExplained",false))finishAccess(false)
                }
            }
            LaunchedEffect(pairOnFirstStart,foreground,Hub.running,Hub.state.str("id")){
                if(pairOnFirstStart && foreground && Hub.running && Hub.state.str("id").isNotEmpty()){
                    pairOnFirstStart=false
                    if(!chooseSend && Hub.state.rows("devices").isEmpty())pairing(true)
                }
            }
            ScreenWeaveApp(this)
        }
        if(savedInstanceState==null)processShare(intent)
        if(!BuildConfig.TELEVISION && Build.VERSION.SDK_INT>=26)window.decorView.setOnCapturedPointerListener{_,e->InputService.instance?.handleRelative(e)?:fallbackRelative(e)}
    }
    override fun onSaveInstanceState(outState:Bundle){
        outState.putBoolean("firstStart",startAfterAccess)
        outState.putBoolean("openedAccess",openedSettings)
        super.onSaveInstanceState(outState)
    }
    override fun onNewIntent(intent:Intent){super.onNewIntent(intent);setIntent(intent);processShare(intent)}
    @Suppress("DEPRECATION")
    private fun processShare(i:Intent?){
        if(i?.getBooleanExtra("openTransfers",false)==true){page=3;tvDetails=true}
        val list=when(i?.action){
            Intent.ACTION_SEND->listOfNotNull(i.getParcelableExtra<Uri>(Intent.EXTRA_STREAM))
            Intent.ACTION_SEND_MULTIPLE->i.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)?.toList()?:emptyList()
            else->emptyList()
        }.filter{it.scheme=="content"&&it.authority!="$packageName.files"}.distinct()
        if(list.size>128){Hub.note("一次可发送 1 至 128 项，请分批选择");return}
        if(list.isNotEmpty()){Hub.pick=list;chooseSend=true;page=3;tvDetails=true}
    }
    private var checkedResume=false
    override fun onStart(){
        super.onStart();foreground=true;Hub.inApp=true;InputService.instance?.bubbleChanged()
        if(checkedResume)return
        checkedResume=true
        if(!Hub.running && intent.action==Intent.ACTION_MAIN && (intent.hasCategory(Intent.CATEGORY_LAUNCHER)||intent.hasCategory(Intent.CATEGORY_LEANBACK_LAUNCHER))
            && !getSystemService(android.app.KeyguardManager::class.java).isDeviceLocked
            && DeskService.resumeOnOpen(this))startDesk()
    }
    override fun onResume(){
        super.onResume()
        Updates.onResume(this)
        if(openedSettings){
            returnedWithoutAccess=!Hub.access
            openedSettings=false
        }
        if(Build.VERSION.SDK_INT>=33)companionLink?.refresh()
        Hub.activity=this;Hub.active?.reconcileScreen();Hub.refresh();Hub.active?.report();inboxVersion++
        InputService.instance?.resumeNative(foreground=true)
    }
    override fun onWindowFocusChanged(hasFocus:Boolean){super.onWindowFocusChanged(hasFocus);Hub.focused=hasFocus;if(hasFocus){Hub.active?.reconcileScreen();Hub.active?.clipboard?.onFocus()}}
    override fun onConfigurationChanged(newConfig:Configuration){super.onConfigurationChanged(newConfig);Hub.active?.report()}
    override fun onStop(){
        foreground=false
        Hub.active?.clipboard?.cancelDeferred()
        if(pair)pairing(false)
        if(focusPad){releasePointer();if(Hub.running)Hub.action("release")}
        Hub.focused=false
        if(Hub.activity===this){Hub.inApp=false;InputService.instance?.bubbleChanged()}
        super.onStop()
    }
    override fun onDestroy(){
        if(Hub.activity===this){Hub.activity=null;Hub.focused=false}
        super.onDestroy()
    }
    internal fun start(){
        if(Build.VERSION.SDK_INT>=33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS)!=PackageManager.PERMISSION_GRANTED){
            permission.launch(Manifest.permission.POST_NOTIFICATIONS)
        }else startDesk()
    }
    private fun startDesk(){
        runCatching{androidx.core.content.ContextCompat.startForegroundService(this,Intent(this,DeskService::class.java))}.onFailure{Hub.error="无法在后台启动，请保持应用在前台再试"}
    }
    internal fun stop(){
        DeskService.rememberRunning(this,false)
        if(Hub.running)stopService(Intent(this,DeskService::class.java))
    }
    internal fun pairing(visible:Boolean){
        pair=visible
        if(!visible)NearbyLinks.dismiss()
        if(Hub.running)Hub.action("pairing","enabled" to visible)
    }
    internal fun accessibility(){
        openedSettings=true
        val opened=listOf(Settings.ACTION_ACCESSIBILITY_SETTINGS,Settings.ACTION_SETTINGS).any{action->
            runCatching{startActivity(Intent(action))}.isSuccess
        }
        if(!opened){openedSettings=false;returnedWithoutAccess=true;Hub.note("请在系统设置中打开无障碍服务")}
    }
    internal fun chooseInbox(){folder.launch(null)}
    internal fun chooseFiles(id:String,mode:String,tree:Boolean=false){
        Hub.pendingShare=Triple(Hub.handle,id,mode to Hub.state.map().str("epoch"))
        if(tree)treePicker.launch(null)else picker.launch(arrayOf("*/*"))
    }
    internal val receivedRoot get()=File(filesDir,"received")
    internal var browse by mutableStateOf<File?>(null)
    internal fun received():List<File> = (browse?:receivedRoot).listFiles()
        ?.filter{it.isFile||it.isDirectory&&!(it.name.startsWith(".sw-")&&it.name.endsWith(".part"))}
        ?.sortedWith(compareByDescending<File>{it.isDirectory}.thenByDescending{it.lastModified()})?:emptyList()
    internal fun openFile(f:File){
        val uri=FileProvider.getUriForFile(this,"local.screenweave.files",f)
        val i=Intent(Intent.ACTION_VIEW).apply{setDataAndType(uri,contentResolver.getType(uri)?:"*/*");addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)}
        runCatching{startActivity(Intent.createChooser(i,"打开文件"))}.onFailure{Hub.note("没有找到支持此文件的应用")}
    }
    internal fun identify(){
        InputService.instance?.let{it.identify();return}
        val v=Hub.state;val n=v.map().rows("screens").indexOfFirst{it.str("node")==v.str("id")&&it.str("id")=="builtin"}
        if(n>=0){showNumber=(n+1).toString();Hub.main.postDelayed({showNumber=""},2400)}
    }
    internal fun requestPointer(){
        if(!focusPad||Build.VERSION.SDK_INT<26)return
        window.decorView.apply{isFocusableInTouchMode=true;requestFocus();post{if(hasWindowFocus())requestPointerCapture()}}
    }
    internal fun releasePointer(){
        if(Build.VERSION.SDK_INT>=26&&window.decorView.hasPointerCapture())window.decorView.releasePointerCapture()
    }
    private fun fallbackRelative(e:MotionEvent):Boolean{
        if(!focusPad)return false
        return when(e.actionMasked){
            MotionEvent.ACTION_MOVE->Hub.mouse(5,dx=e.x.toDouble(),dy=e.y.toDouble())
            MotionEvent.ACTION_DOWN,MotionEvent.ACTION_UP->Hub.mouse(1,code=1,down=e.actionMasked==MotionEvent.ACTION_DOWN)
            MotionEvent.ACTION_SCROLL->Hub.mouse(2,dx=e.getAxisValue(MotionEvent.AXIS_HSCROLL).toDouble(),dy=e.getAxisValue(MotionEvent.AXIS_VSCROLL).toDouble())
            else->false
        }
    }
    override fun dispatchGenericMotionEvent(event:MotionEvent):Boolean{
        if(focusPad&&event.isFromSource(InputDevice.SOURCE_MOUSE)&&event.actionMasked==MotionEvent.ACTION_HOVER_MOVE){
            val d=Hub.state.rows("displays").firstOrNull{it.str("id")=="builtin"}
            if(d!=null){
                val w=d.num("w");val h=d.num("h")
                // Edge targets scale with density; 8 raw pixels are too thin
                // to hit on high-density tablets.
                val edge=(8*resources.displayMetrics.density).toInt().coerceAtLeast(8)
                val x=event.rawX.toDouble().coerceIn(0.0,w-1.0);val y=event.rawY.toDouble().coerceIn(0.0,h-1.0)
                val dx=if(x>=w-edge)12.0 else if(x<edge)-12.0 else 0.0
                val dy=if(y>=h-edge)12.0 else if(y<edge)-12.0 else 0.0
                if((dx!=0.0||dy!=0.0)&&Hub.mouse(0,x,y,dx,dy)){Hub.trackedMouse=event.deviceId;requestPointer();return true}
            }
        }
        return super.dispatchGenericMotionEvent(event)
    }
    // ComponentActivity inherits this public Activity callback from androidx.core.
    @android.annotation.SuppressLint("RestrictedApi")
    override fun dispatchKeyEvent(event:KeyEvent):Boolean{
        if(focusPad&&!Hub.access&&event.deviceId>=0){
            if(event.keyCode==KeyEvent.KEYCODE_ESCAPE&&event.isCtrlPressed&&event.isAltPressed){
                Hub.action("pause","paused" to true);releasePointer();focusPad=false;return true
            }
            androidToHid[event.keyCode]?.let{if(Hub.mouse(3,code=it,down=event.action==KeyEvent.ACTION_DOWN))return true}
        }
        return super.dispatchKeyEvent(event)
    }
}
