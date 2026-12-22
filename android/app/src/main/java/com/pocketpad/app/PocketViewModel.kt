package com.pocketpad.app

import android.app.Application
import android.content.Context
import android.os.Build
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.pocketpad.app.transport.Discovery
import com.pocketpad.app.transport.PadConnection
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch

/**
 * Owns the connection and the screen it drives. Both survive the activity being
 * recreated (dark mode, font size, language), and the connection is closed when
 * the activity is really gone: an orphaned one keeps its player slot on the PC.
 */
class PocketViewModel(app: Application) : AndroidViewModel(app) {

    private val prefs = app.getSharedPreferences("pocketpad", Context.MODE_PRIVATE)

    var ui by mutableStateOf<UiState>(UiState.Idle())

    private var connection: PadConnection? = null
    private var search: Job? = null

    fun connect(host: String, code: String) =
        attempt(host, Discovery.normalizeCode(code), searched = false)

    /** Back to the connect screen, freeing the player slot. */
    fun leave() {
        drop()
        ui = UiState.Idle()
    }

    override fun onCleared() = drop()

    private fun drop() {
        search?.cancel()
        search = null
        connection?.close()
        connection = null
    }

    // [searched]: this attempt already came from discovery, so a failure is
    // final instead of searching again in a loop.
    private fun attempt(host: String, token: String, searched: Boolean) {
        drop()
        val usb = PadConnection.isUsbHost(host)
        ui = UiState.Connecting(if (usb) "Connecting over USB…" else "Connecting…")
        // A USB link needs no address or code, so it must not overwrite the
        // remembered Wi-Fi PC.
        if (!usb) prefs.edit().putString("host", host).putString("token", token).apply()
        val name = "${Build.MANUFACTURER} ${Build.MODEL}".trim()
        val conn = PadConnection(host.trim(), token, name)
        connection = conn
        conn.start { event ->
            viewModelScope.launch {
                if (conn === connection) onEvent(conn, event, usb, token, searched)
            }
        }
    }

    private fun onEvent(
        conn: PadConnection,
        event: PadConnection.Event,
        usb: Boolean,
        token: String,
        searched: Boolean,
    ) {
        ui = when (event) {
            is PadConnection.Event.Connected -> UiState.Playing(conn, null)
            is PadConnection.Event.Latency ->
                (ui as? UiState.Playing)?.copy(latencyMs = event.rttMs) ?: ui
            is PadConnection.Event.Rejected ->
                UiState.Idle(friendlyError("rejected", event.reason))
            is PadConnection.Event.Disconnected ->
                if (ui is UiState.Connecting && !searched && token.isNotBlank()) {
                    // Saved address is dead — the PC probably got a new one. Ask
                    // the Wi-Fi who holds our code (PROTOCOL.md "Discovery") and
                    // retry there.
                    search = viewModelScope.launch {
                        val found = Discovery.find(token)
                        search = null
                        if (found != null) attempt(found, token, searched = true)
                        else ui = UiState.Idle(friendlyError("failed", event.error))
                    }
                    UiState.Connecting("Looking for your PC on this Wi-Fi…")
                } else if (ui is UiState.Connecting) {
                    UiState.Idle(friendlyError(if (usb) "usb-failed" else "failed", event.error))
                } else {
                    UiState.Idle(event.error?.let { friendlyError("lost", it) })
                }
        }
    }
}
