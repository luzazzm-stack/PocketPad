package com.pocketpad.app.ui

/**
 * Turns fractional pointer movement into the whole pixels the wire carries,
 * keeping the remainder. Rounding each event on its own dropped slow, precise
 * movement altogether. One instance per gesture.
 */
internal class DeltaCarry {
    private var x = 0f
    private var y = 0f

    fun add(dx: Float, dy: Float): Pair<Int, Int> {
        x += dx
        y += dy
        val wholeX = x.toInt()
        val wholeY = y.toInt()
        x -= wholeX
        y -= wholeY
        return wholeX to wholeY
    }
}
