package com.pocketpad.app.ui

import org.junit.Assert.assertEquals
import org.junit.Test

class DeltaCarryTest {

    @Test
    fun `slow movement adds up instead of vanishing`() {
        val carry = DeltaCarry()
        var x = 0
        var y = 0
        repeat(8) {
            val (dx, dy) = carry.add(0.25f, -0.25f)
            x += dx
            y += dy
        }
        assertEquals(2, x)
        assertEquals(-2, y)
    }

    @Test
    fun `turning back pays the remainder first`() {
        val carry = DeltaCarry()
        assertEquals(1 to 0, carry.add(1.5f, 0f))
        assertEquals(0 to 0, carry.add(-1f, 0f))
    }
}
