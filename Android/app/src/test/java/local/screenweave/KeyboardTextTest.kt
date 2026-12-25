package local.screenweave

import android.text.InputType
import local.screenweave.KeyboardText.Edit
import org.junit.Assert.*
import org.junit.Test

class KeyboardTextTest {
    @Test fun lettersNumbersAndBackspace() {
        var e=Edit("",0)
        for(c in listOf("a","b","1","2",null,"c"))e=KeyboardText.edit(e.text,e.cursor,e.cursor,c)!!
        assertEquals(Edit("ab1c",4),e)
    }
    @Test fun selectionAndCodePointBoundaries() {
        assertEquals(Edit("axd",2),KeyboardText.edit("abcd",3,1,"x"))
        assertEquals(Edit("ad",1),KeyboardText.edit("abcd",1,3,null))
        assertEquals(Edit("XY",1),KeyboardText.edit("X👋Y",3,3,null))
        assertEquals(Edit("XY",1),KeyboardText.edit("X👋Y",1,1,null,true))
        assertEquals(Edit("ok",0),KeyboardText.edit("ok",0,0,null))
        assertNull(KeyboardText.edit("X👋Y",2,2,"b"))
        assertEquals(Edit("b",1),KeyboardText.edit("",-1,-1,"b"))
        assertNull(KeyboardText.edit("ok",-1,-1,"b"))
        assertNull(KeyboardText.edit("ok",1,12,null))
        assertNull(KeyboardText.edit("a".repeat(16384),0,0,"b"))
    }
    @Test fun distinguishEmptyAndroid7EditTextFromTextWithMissingSelection() {
        fun empty(api:Int=24,standard:Boolean=true,text:Boolean=true,hint:Boolean=false,
                  start:Int=-1,end:Int=-1,movement:Int=0,select:Boolean=false)=
            KeyboardText.emptyEditor(api,standard,text,hint,start,end,movement,select)
        assertTrue(empty()) // API 24 returns the placeholder as the node text.
        assertTrue(empty(text=false))
        assertTrue(empty(api=26,hint=true))
        assertTrue(empty(api=28,text=false))
        assertFalse(empty(api=26))
        assertFalse(empty(standard=false))
        assertFalse(empty(start=0,end=0))
        assertFalse(empty(movement=31))
        assertFalse(empty(select=true))
    }
    @Test fun passwordVariantsNeverUseNodeEditing() {
        for(v in listOf(InputType.TYPE_TEXT_VARIATION_PASSWORD,InputType.TYPE_TEXT_VARIATION_WEB_PASSWORD,
                InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD))
            assertTrue(KeyboardText.secret(InputType.TYPE_CLASS_TEXT or v or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS))
        assertTrue(KeyboardText.secret(InputType.TYPE_CLASS_NUMBER or InputType.TYPE_NUMBER_VARIATION_PASSWORD))
        assertFalse(KeyboardText.secret(InputType.TYPE_CLASS_NUMBER))
        assertFalse(KeyboardText.secret(InputType.TYPE_CLASS_TEXT))
    }
}
