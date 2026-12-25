package local.screenweave

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.InputMethod
import android.os.Build
import android.os.Bundle
import android.text.InputType
import android.view.Display
import android.view.KeyEvent
import android.view.accessibility.AccessibilityNodeInfo as Node

/** A null insertion means backspace/forward delete. Invalid offsets never replace a field. */
internal object KeyboardText {
    data class Edit(val text:String,val cursor:Int)
    private const val LIMIT=16384
    fun edit(text:String,anchor:Int,focus:Int,insert:String?,forward:Boolean=false):Edit? {
        // An empty Android EditText showing a hint can report (-1, -1).
        // Only an empty field has one unambiguous insertion position.
        if(text.isEmpty() && anchor==-1 && focus==-1)return Edit(insert.orEmpty(),insert.orEmpty().length)
        if(text.length>LIMIT || anchor !in 0..text.length || focus !in 0..text.length)return null
        var a=minOf(anchor,focus)
        var b=maxOf(anchor,focus)
        fun splitsPair(i:Int)=i in 1 until text.length && text[i].isLowSurrogate() && text[i-1].isHighSurrogate()
        if(splitsPair(a)||splitsPair(b))return null
        if(insert==null && a==b){
            if(forward && b<text.length)b=text.offsetByCodePoints(b,1)
            if(!forward && a>0)a=text.offsetByCodePoints(a,-1)
        }
        val add=insert.orEmpty()
        if(text.length-b+a+add.length>LIMIT)return null
        return Edit(text.replaceRange(a,b,add),a+add.length)
    }
    fun secret(type:Int):Boolean {
        val variation=type and InputType.TYPE_MASK_VARIATION
        return when(type and InputType.TYPE_MASK_CLASS){
            InputType.TYPE_CLASS_NUMBER->variation==InputType.TYPE_NUMBER_VARIATION_PASSWORD
            InputType.TYPE_CLASS_TEXT->variation==InputType.TYPE_TEXT_VARIATION_PASSWORD ||
                variation==InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD ||
                variation==InputType.TYPE_TEXT_VARIATION_WEB_PASSWORD
            else->false
        }
    }
    fun printable(event:KeyEvent):String? {
        val cp=event.unicodeChar
        return if(cp>0 && Character.isValidCodePoint(cp) && !Character.isISOControl(cp))
            String(Character.toChars(cp)) else null
    }

    // Normal editors, including those ignoring sendKeyEvent(), accept IME text operations.
    // Never retry a committed input through another route: accessibility writes are asynchronous.
    @android.annotation.TargetApi(33)
    fun commit(connection:InputMethod.AccessibilityInputConnection,insert:String?,forward:Boolean):Boolean {
        if(insert!=null){connection.commitText(insert,1,null);return true}
        val around=connection.getSurroundingText(if(forward)0 else 2,if(forward)2 else 0,0)
            ?:return false
        if(around.selectionStart!=around.selectionEnd)connection.commitText("",1,null)
        else{
            val text=around.text
            val pos=around.selectionStart
            if(pos !in 0..text.length)return false
            if(forward && pos<text.length)
                connection.deleteSurroundingText(0,Character.charCount(Character.codePointAt(text,pos)))
            else if(!forward && pos>0)
                connection.deleteSurroundingText(Character.charCount(Character.codePointBefore(text,pos)),0)
        }
        return true
    }

    // Android 7 exposes an EditText hint as its text. An empty framework
    // editor has neither a selection nor text traversal actions. Do not
    // guess for custom nodes or when there is evidence of real content.
    fun emptyEditor(api:Int,standard:Boolean,hasText:Boolean,showsHint:Boolean,
                    start:Int,end:Int,granularities:Int,canSelect:Boolean):Boolean {
        if(api>=26 && showsHint)return true
        return standard && (api<26 || !hasText) && start == -1 && end == -1 &&
            granularities==0 && !canSelect
    }

    // Older Android and some custom editors expose a focused node but no input connection.
    // Only edit a fresh, visible selection on the requested display. No clipboard or history.
    @Suppress("DEPRECATION")
    fun editFocused(service:AccessibilityService,display:Int,insert:String?,forward:Boolean):Boolean {
        val field=service.findFocus(Node.FOCUS_INPUT)?:return false
        try{
            if(!field.refresh()||!field.isFocused||!field.isEditable||!field.isVisibleToUser||
                !field.isEnabled||field.isPassword||secret(field.inputType)||
                (Build.VERSION.SDK_INT>=34 && field.isAccessibilityDataSensitive))return false
            val window=field.window?:return false
            try{
                if(!window.isActive || (if(Build.VERSION.SDK_INT>=30)window.displayId else Display.DEFAULT_DISPLAY)!=display)
                    return false
            }finally{window.recycle()}
            val actions=field.actionList
            if(actions.none{it.id==Node.ACTION_SET_TEXT})return false
            val canSelect=actions.any{it.id==Node.ACTION_SET_SELECTION}
            val empty=emptyEditor(Build.VERSION.SDK_INT,field.className?.toString()=="android.widget.EditText",
                !field.text.isNullOrEmpty(),Build.VERSION.SDK_INT>=26 && field.isShowingHintText,
                field.textSelectionStart,field.textSelectionEnd,field.movementGranularities,canSelect)
            val old=if(empty)"" else field.text?.let{
                if(it.length>LIMIT)return false
                it.toString()
            }?:return false
            val change=edit(old,field.textSelectionStart,field.textSelectionEnd,insert,forward)?:return false
            if(change.text==old&&change.cursor==field.textSelectionStart&&change.cursor==field.textSelectionEnd)return true
            if(change.cursor!=change.text.length && !canSelect)return false
            if(!field.performAction(Node.ACTION_SET_TEXT,Bundle().apply{
                putCharSequence(Node.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE,change.text)
            }))return false
            if(canSelect && change.cursor!=change.text.length)
                field.performAction(Node.ACTION_SET_SELECTION,Bundle().apply{
                    putInt(Node.ACTION_ARGUMENT_SELECTION_START_INT,change.cursor)
                    putInt(Node.ACTION_ARGUMENT_SELECTION_END_INT,change.cursor)
                })
            return true
        }finally{field.recycle()}
    }
}
