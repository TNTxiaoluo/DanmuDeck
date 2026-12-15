package com.danmudeck.relay

import org.java_websocket.WebSocket
import org.java_websocket.handshake.ClientHandshake
import org.java_websocket.server.WebSocketServer
import org.json.JSONObject
import java.net.InetSocketAddress

// ws://<phone>:9959/dd — the consoles connect out to the phone (retail Xbox
// cannot accept inbound LAN connections), pair or authenticate, then receive
// cast commands and report playback state.
class RelayServer(port: Int) : WebSocketServer(InetSocketAddress(port)) {
    init {
        isReuseAddr = true
        connectionLostTimeout = 30
    }

    private fun peer(conn: WebSocket): Peer? = conn.getAttachment<Peer>()

    override fun onOpen(conn: WebSocket, handshake: ClientHandshake) {
        if (handshake.resourceDescriptor?.substringBefore('?') != Protocol.WS_PATH) {
            conn.close(1008, "path")
            return
        }
        val peer = Peer(conn)
        conn.setAttachment(peer)
        RelayHub.peers.add(peer)
        RelayHub.record("连接：${peer.address}")
    }

    override fun onClose(conn: WebSocket, code: Int, reason: String?, remote: Boolean) {
        val peer = peer(conn) ?: return
        RelayHub.peers.remove(peer)
        Screenshots.abortAll(peer)
        RelayHub.record("断开：${peer.name.ifEmpty { peer.address }}")
        if (peer.state == PeerState.PAIRING) RelayHub.pairEvent(PairEvent.Candidates(RelayHub.pairingCandidates()))
        RelayHub.changed()
    }

    override fun onError(conn: WebSocket?, ex: Exception) {
        RelayHub.record("WebSocket 错误：${ex.javaClass.simpleName} ${ex.message ?: ""}")
        if (conn == null) RelayHub.failure = "端口 ${Protocol.WS_PORT} 无法监听"
    }

    override fun onStart() {
        RelayHub.record("WebSocket 监听 ${Protocol.WS_PORT}")
    }

    override fun onMessage(conn: WebSocket, message: String) {
        val peer = peer(conn) ?: return
        val m = try { JSONObject(message) } catch (e: Exception) { return }
        when (m.optString("t")) {
            "hello" -> hello(peer, m)
            "auth" -> auth(peer, m)
            "paired" -> paired(peer, m)
            "pair_fail" -> {
                val left = m.optInt("left", 0)
                RelayHub.record("配对码错误，剩余 $left 次（${peer.name}）")
                RelayHub.pairEvent(PairEvent.Failed(left))
            }
            "ping" -> peer.send(JSONObject().put("t", "pong"))
            else -> if (peer.state == PeerState.ONLINE) online(peer, m)
        }
    }

    private fun hello(peer: Peer, m: JSONObject) {
        peer.deviceId = m.optString("deviceId").take(64)
        peer.platform = m.optString("platform").lowercase()
        peer.name = m.optString("name").take(64).ifBlank { peer.platform }
        peer.appVersion = m.optString("appVersion").take(32)
        peer.nonceD = m.optString("nonce").take(64)
        peer.nonceR = Protocol.nonce()
        if (peer.deviceId.isEmpty() || peer.nonceD.length < 16) {
            peer.socket.close(1008, "hello")
            return
        }
        val pairing = Store.pairing(peer.deviceId)
        when {
            pairing != null -> {
                peer.state = PeerState.CHALLENGED
                peer.send(JSONObject().put("t", "challenge").put("nonce", peer.nonceR)
                    .put("mac", Protocol.relayMac(pairing.key, peer.nonceD, peer.nonceR)))
            }
            RelayHub.pairingTarget != null && RelayHub.pairingTarget == peer.platform -> {
                peer.state = PeerState.PAIRING
                peer.send(JSONObject().put("t", "pair_begin").put("nonce", peer.nonceR)
                    .put("relayId", Store.relayId).put("relayName", Store.phoneName).put("relayPlatform", "android")
                    .put("features", Protocol.features()))
                RelayHub.record("${peer.name} 正在显示配对码")
                RelayHub.pairEvent(PairEvent.Candidates(RelayHub.pairingCandidates()))
            }
            else -> {
                peer.send(JSONObject().put("t", "unpaired"))
                peer.socket.close(1000, "unpaired")
            }
        }
        RelayHub.changed()
    }

    private fun auth(peer: Peer, m: JSONObject) {
        if (peer.state != PeerState.CHALLENGED) return
        val pairing = Store.pairing(peer.deviceId) ?: return peer.socket.close(1008, "auth")
        if (!Protocol.same(m.optString("mac"), Protocol.deviceMac(pairing.key, peer.nonceR, peer.nonceD))) {
            RelayHub.record("认证失败：${peer.name}")
            peer.socket.close(1008, "auth")
            return
        }
        // Another connection of the same device is stale.
        for (other in RelayHub.peers) if (other !== peer && other.deviceId == peer.deviceId) try { other.socket.close() } catch (e: Exception) { }
        peer.state = PeerState.ONLINE
        if (pairing.name != peer.name) Store.rename(peer.deviceId, peer.name)
        peer.send(JSONObject().put("t", "authed").put("relayName", Store.phoneName).put("relayPlatform", "android")
            .put("features", Protocol.features()))
        RelayHub.record("${peer.name} 已上线")
        RelayHub.changed()
    }

    private fun paired(peer: Peer, m: JSONObject) {
        val code = peer.pendingCode
        if (peer.state != PeerState.PAIRING || code == null) return
        val key = Protocol.pairKey(code, peer.nonceR, peer.nonceD)
        // The device proves it derived the same key.
        if (!Protocol.same(m.optString("mac"), Protocol.deviceMac(key, peer.nonceR, peer.nonceD))) {
            peer.socket.close(1008, "pair")
            return
        }
        Store.savePairing(Pairing(peer.deviceId, peer.name, peer.platform, key, System.currentTimeMillis()))
        peer.state = PeerState.ONLINE
        peer.foregroundAt = System.currentTimeMillis()
        RelayHub.record("配对成功：${peer.name}")
        RelayHub.endPairing()
        RelayHub.pairEvent(PairEvent.Succeeded(peer.name))
        RelayHub.changed()
    }

    private fun online(peer: Peer, m: JSONObject) {
        when (m.optString("t")) {
            "ack" -> RelayHub.ack(m.optInt("id"), m.optBoolean("ok", true), m.optJSONObject("result"))
            "status" -> peer.status = m
            "file_begin" -> if (!Screenshots.begin(peer, m)) peer.send(JSONObject().put("t", "file_saved").put("id", m.optInt("id")).put("ok", false))
            "file_chunk" -> Screenshots.chunk(peer, m)
            "file_end" -> {
                val shot = Screenshots.end(peer, m)
                peer.send(JSONObject().put("t", "file_saved").put("id", m.optInt("id")).put("ok", shot != null))
                if (shot != null && shot.isLog) {
                    RelayHub.record("收到日志：${shot.file.name}（${peer.name}）")
                    RelayHub.changed()
                } else if (shot != null) {
                    RelayHub.record("收到截图：${shot.file.name}（${peer.name}）")
                    RelayHub.screenshotReceived(shot)
                }
            }
            "focus" -> {
                if (m.optBoolean("foreground")) peer.foregroundAt = System.currentTimeMillis()
                RelayHub.changed()
            }
        }
    }
}
