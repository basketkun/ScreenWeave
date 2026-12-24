package local.screenweave

import android.accessibilityservice.AccessibilityService
import android.graphics.*
import android.os.Build
import android.view.Surface
import android.view.SurfaceControl
import androidx.annotation.RequiresApi

/** A tiny static buffer. On Android 14+ moving the pointer changes just the
 * compositor position, never a WindowManager layout or an app-wide redraw. */
@RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
internal class CursorLayer(private val host:AccessibilityService,private val displayId:Int){
    private val layer=SurfaceControl.Builder().setName("ScreenWeave pointer")
        .setBufferSize(42,46).setFormat(PixelFormat.RGBA_8888).build()
    private val t=SurfaceControl.Transaction()
    fun show(x:Float,y:Float){
        val surface=Surface(layer)
        try{
            val canvas=surface.lockCanvas(null)
            try{
                canvas.drawColor(Color.TRANSPARENT,PorterDuff.Mode.CLEAR)
                PointerShape.draw(canvas)
            }finally{surface.unlockCanvasAndPost(canvas)}
        }finally{surface.release()}
        host.attachAccessibilityOverlayToDisplay(displayId,layer)
        t.setLayer(layer,1).setPosition(layer,x-2f,y-2f).setVisibility(layer,true).apply()
    }
    fun move(x:Float,y:Float){
        check(layer.isValid)
        t.setPosition(layer,x-2f,y-2f).apply()
    }
    fun close(){
        runCatching{t.setVisibility(layer,false).reparent(layer,null).apply()}
        t.close();layer.release()
    }
}

internal object PointerShape{
    private val dark=Paint(Paint.ANTI_ALIAS_FLAG).apply{color=Color.rgb(26,29,35)}
    private val light=Paint(Paint.ANTI_ALIAS_FLAG).apply{style=Paint.Style.STROKE;strokeWidth=3f;color=Color.WHITE;strokeJoin=Paint.Join.ROUND}
    private val path=Path().apply{moveTo(2f,2f);lineTo(4f,34f);lineTo(12f,26f);lineTo(18f,38f);lineTo(24f,35f);lineTo(18f,23f);lineTo(29f,22f);close()}
    fun draw(canvas:Canvas){canvas.drawPath(path,dark);canvas.drawPath(path,light)}
}
