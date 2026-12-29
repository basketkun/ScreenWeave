package local.screenweave

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class WheelGeometryTest {
    @Test fun pairStaysParallelAndInsideScreen() {
        for (height in floatArrayOf(400f, 899f, 1847f)) {
            for (density in floatArrayOf(1f, 1.5f, 2f, 3.5f)) {
                val gap = WheelGeometry.gap(density, height)
                assertTrue(gap >= 1f && gap < height)
                for (y in floatArrayOf(-50f, 1f, height / 2, height - 1f, height + 80f)) {
                    val first = WheelGeometry.anchor(y, height, gap)
                    val second = first + gap
                    assertTrue(first >= 1f && first <= height - gap + 0.001f)
                    assertTrue(second >= 1f + gap - 0.001f && second <= height + 0.001f)
                    // A value below the anchor floor clamps back to the floor.
                    assertEquals(1f, WheelGeometry.anchor(-100f, height, gap), 0.001f)
                    assertEquals(height - gap, WheelGeometry.anchor(height + 100f, height, gap), 0.001f)
                }
            }
        }
    }

    @Test fun gapIsCappedAndLeavesBottomRoom() {
        val gap = WheelGeometry.gap(3f, 3000f)
        assertEquals(288f, gap, 0.001f)
        val tall = WheelGeometry.gap(1f, 500f)
        assertEquals(75f, tall, 0.001f)
        val tiny = WheelGeometry.gap(1f, 4f)
        assertEquals(1f, tiny, 0.001f)
        // Small screens never produce an inverted anchor range.
        assertTrue(WheelGeometry.anchor(2f, 4f, 1f) <= 3f)
        assertTrue(WheelGeometry.anchor(0f, 4f, 1f) >= 1f)
    }
}
