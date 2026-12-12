package com.danmudeck.relay

import android.os.Handler
import android.os.Looper
import android.util.Log
import org.java_websocket.WebSocket
import org.json.JSONObject
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

enum class PeerState { HELLO, PAIRING, CHALLENGED, ONLINE }

class Peer(val socket: WebSocket) {
    @Volatile var deviceId = ""
    @Volatile var name = ""
    @Volatile var platform = ""
    @Volatile var appVersion = ""
    @Volatile var nonceD = ""
    @Volatile var nonceR = ""
    @Volatile var state = PeerState.HELLO
    @Volatile var foregroundAt = 0L
    @Volatile var connectedAt = System.currentTimeMillis()
    @Volatile var status: JSONObject? = null
    @Volatile var pendingCode: String? = null
    val address: String get() = try { socket.remoteSocketAddress?.address?.hostAddress ?: "" } catch (e: Exception) { "" }

    fun send(message: JSONObject) {
        try { if (socket.isOpen) socket.send(message.toString()) } catch (e: Exception) { }
    }
}

sealed class PairEvent {
    data class Candidates(val count: Int) : PairEvent()
    data class Failed(val left: Int) : PairEvent()
    data class Succeeded(val name: String) : PairEvent()
}

// Shared state between the service, the WebSocket server, the NVA receiver and the UI.
object RelayHub {
    private const val TAG = "DDRelay"
    private val main = Handler(Looper.getMainLooper())
    private val listeners = CopyOnWriteArraySet<() -> Unit>()
    private val pairListeners = CopyOnWriteArraySet<(PairEvent) -> Unit>()
    private val pending = ConcurrentHashMap<Int, CompletableFuture<JSONObject?>>()
    private val nextId = AtomicInteger()
    private val timer = Executors.newSingleThreadScheduledExecutor()
    private val log = ArrayDeque<String>()

    val peers = CopyOnWriteArrayList<Peer>()
    @Volatile var running = false
    @Volatile var localIp: String? = null
    @Volatile var failure: String? = null
    @Volatile var pairingTarget: String? = null
        private set
    // Set by the service: the NVA receiver advertises 我的小电视 only while a device is online.
    @Volatile var onOnlineChanged: ((Boolean) -> Unit)? = null
    private var lastOnline = false
    // files/relay.log: kept across logcat rotation for diagnostics (adb run-as).
    @Volatile var logFile: java.io.File? = null

    // Set by the service: posts the 收到截图 notification.
    @Volatile var onScreenshot: ((Screenshots.Shot) -> Unit)? = null

    fun screenshotReceived(shot: Screenshots.Shot) {
        onScreenshot?.invoke(shot)
        main.post { for (l in listeners) l() }
    }

    fun addListener(l: () -> Unit) = listeners.add(l)
    fun removeListener(l: () -> Unit) = listeners.remove(l)
    fun addPairListener(l: (PairEvent) -> Unit) = pairListeners.add(l)
    fun removePairListener(l: (PairEvent) -> Unit) = pairListeners.remove(l)

    fun changed() {
        val online = onlinePeers().isNotEmpty()
        if (online != lastOnline) {
            lastOnline = online
            onOnlineChanged?.invoke(online)
        }
        main.post { for (l in listeners) l() }
    }

    fun pairEvent(e: PairEvent) = main.post { for (l in pairListeners) l(e) }

    fun record(text: String) {
        Log.i(TAG, text)
        val line = SimpleDateFormat("HH:mm:ss", Locale.US).format(Date()) + "  " + text
        synchronized(log) {
            log.addLast(line)
            while (log.size > 40) log.removeFirst()
            logFile?.let { f ->
                try {
                    if (f.length() > 512 * 1024) f.renameTo(java.io.File(f.parentFile, "relay.previous.log"))
                    f.appendText(SimpleDateFormat("MM-dd ", Locale.US).format(Date()) + line + "\n")
                } catch (e: Exception) { }
            }
        }
        main.post { for (l in listeners) l() }
    }

    fun recent(count: Int): List<String> = synchronized(log) { log.toList().takeLast(count).reversed() }

    fun onlinePeers() = peers.filter { it.state == PeerState.ONLINE }

    fun isOnline(deviceId: String) = peers.any { it.deviceId == deviceId && it.state == PeerState.ONLINE }

    // Commands go to the paired device that was most recently in the foreground.
    fun target(): Peer? = onlinePeers().maxWithOrNull(compareBy<Peer>({ it.foregroundAt }, { it.connectedAt }))

    fun status(): JSONObject? = target()?.status

    fun beginPairing(target: String) {
        pairingTarget = target
        record("等待配对：$target")
        changed()
        // Already-connected candidates of the other type are not affected.
    }

    fun endPairing() {
        if (pairingTarget == null) return
        pairingTarget = null
        for (p in peers.filter { it.state == PeerState.PAIRING }) {
            p.send(JSONObject().put("t", "pair_cancel"))
            try { p.socket.close() } catch (e: Exception) { }
        }
        changed()
    }

    fun pairingCandidates() = peers.count { it.state == PeerState.PAIRING }

    // The user typed the code shown on the console: every waiting candidate gets a proof;
    // only the one that shows this code accepts it.
    fun submitCode(code: String): Int {
        val candidates = peers.filter { it.state == PeerState.PAIRING }
        for (p in candidates) {
            p.pendingCode = code
            p.send(JSONObject().put("t", "pair_proof").put("mac", Protocol.pairProof(code, p.nonceR, p.nonceD)))
        }
        record("已发送配对码到 ${candidates.size} 台设备")
        return candidates.size
    }

    fun unpair(deviceId: String) {
        Store.removePairing(deviceId)
        for (p in peers.filter { it.deviceId == deviceId }) {
            p.send(JSONObject().put("t", "unpaired"))
            try { p.socket.close() } catch (e: Exception) { }
        }
        record("已取消配对：$deviceId")
        changed()
    }

    // Returns the device's ack (null on timeout or with no online device).
    fun sendCommand(action: String, params: JSONObject): CompletableFuture<JSONObject?> {
        val future = CompletableFuture<JSONObject?>()
        val peer = target()
        if (peer == null) {
            record("指令 $action 未发送：没有在线设备")
            future.complete(null)
            return future
        }
        val id = nextId.incrementAndGet()
        pending[id] = future
        peer.send(JSONObject().put("t", "cmd").put("id", id).put("action", action).put("params", params))
        record("指令 $action → ${peer.name}")
        timer.schedule({ pending.remove(id)?.complete(null) }, 15, TimeUnit.SECONDS)
        return future
    }

    fun ack(id: Int, ok: Boolean, result: JSONObject?) {
        pending.remove(id)?.complete(if (ok) result else null)
    }
}
