package local.screenweave

import org.junit.Assert.*
import org.junit.Test
import local.screenweave.PointerRoute.Path.*

class PointerRecoveryTest {
    @Test fun sleepKeepsOnlyTheExistingBindingAndNeverEnablesInput() {
        val s = PointerSession()
        assertFalse(s.update(false, "A", true, false))
        assertTrue(s.update(true, "A", false, false))
        assertTrue(s.update(false, "A", true, true))
        assertEquals(PointerSession.Mode.ASLEEP, s.mode)
        assertFalse(s.update(true, "A", true, true))
        assertTrue(s.update(false, "A", false, true))
        assertEquals(PointerSession.Mode.REJOINING, s.mode)
        repeat(30) { assertFalse(s.update(false, "A", false, true)) }
        assertTrue(s.update(true, "A", false, true))
        assertEquals(PointerSession.Mode.RECEIVING, s.mode)
        assertTrue(s.update(false, "A", false, true))
        assertEquals(PointerSession.Mode.OFF, s.mode)
    }
    @Test fun revokeDifferentSourceUnboundWorkerAndGuestsNeverKeepAWorker() {
        for ((source, bound) in listOf(null to true, "B" to true, "A" to false)) {
            val s = PointerSession()
            s.update(true, "A", false, false)
            s.update(false, "A", true, true)
            s.update(false, source, true, bound)
            assertEquals(PointerSession.Mode.OFF, s.mode)
        }
        val guest = PointerSession()
        guest.update(true, null, false, false)
        guest.update(false, null, true, true)
        assertEquals(PointerSession.Mode.OFF, guest.mode)
    }
    @Test fun nativeRebindDuringDragKeepsTouchUntilFinalUp() {
        val r = PointerRoute()
        assertEquals(TOUCH, r.button(1, true, false, false))
        assertEquals(TOUCH, r.path(true, true))
        assertEquals(TOUCH, r.button(2, true, true, false))
        assertEquals(TOUCH, r.button(1, false, true, false))
        assertEquals(TOUCH, r.button(2, false, true, false))
        assertEquals(TOUCH, r.path(true, true))
        assertEquals(NATIVE, r.path(true, false))
    }
    @Test fun nativeDisconnectNeverTriggersFallbackGlobalAction() {
        for (code in 1..5) {
            val r = PointerRoute()
            assertEquals(NATIVE, r.button(code, true, true, false))
            r.lostNative()
            assertEquals(DISCARD, r.button(code, false, true, false))
            assertEquals(DISCARD, r.button(code, false, false, false))
            assertEquals(TOUCH, r.button(code, true, false, false))
            r.reset()
            assertEquals(DISCARD, r.button(code, false, true, false))
            assertEquals(0, r.buttons)
        }
    }
    @Test fun reentryIsBoundedAndDoesNotResetAnActiveRetry() {
        val r = PointerRetry()
        for (delay in listOf(650L,1800L,4200L)) {
            assertEquals(delay, r.failure(0, true))
            assertFalse(r.resume(1, true))
        }
        assertNull(r.failure(100, true))
        assertFalse(r.resume(60_099, false))
        assertTrue(r.resume(60_100, false))
        assertFalse(r.resume(60_101, false))
        assertNull(r.failure(61_000, false))
        assertTrue(r.resume(61_001, true))
        assertFalse(r.resume(61_002, true))
    }
    @Test fun repeatedTimeoutOnlyNotifiesOnceUntilStable() {
        val r = PointerRetry()
        assertTrue(r.notifyOnce(300))
        repeat(50) { r.restart(); assertFalse(r.notifyOnce(400L + it)) }
        assertTrue(r.notifyOnce(900_300))
        r.stable()
        assertTrue(r.notifyOnce(900_301))
    }
}
