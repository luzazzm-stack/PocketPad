package com.pocketpad.app.ui

import androidx.compose.ui.input.pointer.PointerId
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ChipFingersTest {

    private val fingers = ChipFingers()
    private val a = PointerId(1)
    private val b = PointerId(2)

    @Test
    fun `a finger that landed on a chip stays off the pad until it lifts`() {
        assertFalse(fingers.isForPad(a, pressed = true, justDown = true, consumed = true))
        // The chip does not consume moves; they must still not press anything.
        assertFalse(fingers.isForPad(a, pressed = true, justDown = false, consumed = false))
        assertTrue(fingers.isForPad(b, pressed = true, justDown = true, consumed = false))
        assertFalse(fingers.isForPad(a, pressed = false, justDown = false, consumed = true))
        // Lifted: the same id starting again is an ordinary finger.
        assertTrue(fingers.isForPad(a, pressed = true, justDown = true, consumed = false))
    }

    @Test
    fun `an ordinary finger is used on every event`() {
        assertTrue(fingers.isForPad(a, pressed = true, justDown = true, consumed = false))
        assertTrue(fingers.isForPad(a, pressed = true, justDown = false, consumed = false))
        assertFalse(fingers.isForPad(a, pressed = false, justDown = false, consumed = false))
    }
}
