package com.pocketpad.app.ui

import androidx.compose.ui.input.pointer.PointerId

/**
 * Which fingers the pad may act on. A finger whose touch-down a top-bar chip
 * consumed belongs to that chip until it lifts: the chips consume only the down
 * and the up, so the moves in between would otherwise press whatever control
 * sits underneath — tapping the gear could fire a trigger in the game.
 */
internal class ChipFingers {
    private val chipOwned = mutableSetOf<PointerId>()

    /** Call once for every change of every event, in order. */
    fun isForPad(id: PointerId, pressed: Boolean, justDown: Boolean, consumed: Boolean): Boolean {
        if (!pressed) {
            chipOwned.remove(id)
            return false
        }
        if (justDown && consumed) chipOwned.add(id)
        return !consumed && id !in chipOwned
    }
}
