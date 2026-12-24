package local.screenweave

import org.junit.Assert.*
import org.junit.Test

class WakeDiscoveryTest {
    @Test fun onlyThisSleepCanRequestARateLimitedLinkCheck() {
        val n=WakeNotice("0011223344556677")
        val name="sw-0011223344556677-deadbeef"
        for (other in listOf("","sw-0011223344556677-",name+"x",name.dropLast(1)+"?",name.replace("00","99"))) {
            assertFalse(n.accept(other,0))
        }
        assertTrue(n.accept(name,0))
        assertFalse(n.accept(name,2999))
        assertTrue(n.accept(name.uppercase(),3000))
        assertFalse(WakeNotice("8899aabbccddeeff").accept(name,6000))
    }
    @Test fun publicMarkerRotatesWithEveryNewSubscription() {
        val first=WakeNotice().marker
        assertTrue(Regex("[0-9a-f]{16}").matches(first))
        assertNotEquals(first,WakeNotice().marker)
    }
}
