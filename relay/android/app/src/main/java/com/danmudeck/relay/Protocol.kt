package com.danmudeck.relay

import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

// DanmuDeck relay protocol v1 (shared with src/BiliXbox/Services/RelayProtocol.cs).
//   discovery  NOTIFY * HTTP/1.1 to 239.255.255.250:1900 every 3 s, NT urn:danmudeck:relay:1
//   transport  ws://<relay>:9959/dd, JSON text frames
//   pairing    proof = HMAC(code, "proof" + nonceR + nonceD); K = HMAC(code, "dd-pair" + nonceR + nonceD)
//   reconnect  relay mac = HMAC(K, "r" + nonceD + nonceR); device mac = HMAC(K, "d" + nonceR + nonceD)
object Protocol {
    const val NT = "urn:danmudeck:relay:1"
    const val WS_PORT = 9959
    const val WS_PATH = "/dd"
    const val MAX_PAIR_ATTEMPTS = 5

    private val random = SecureRandom()

    // Announced in pair_begin / authed. "logs": log bundles are kept apart from screenshots (1.0.2).
    fun features(): org.json.JSONArray = org.json.JSONArray().put("logs")

    fun nonce(): String {
        val bytes = ByteArray(16)
        random.nextBytes(bytes)
        return hex(bytes)
    }

    fun hmac(key: ByteArray, message: String): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(message.toByteArray(Charsets.UTF_8))
    }

    fun pairProof(code: String, nonceR: String, nonceD: String): String =
        hex(hmac(code.toByteArray(Charsets.UTF_8), "proof$nonceR$nonceD"))

    fun pairKey(code: String, nonceR: String, nonceD: String): ByteArray =
        hmac(code.toByteArray(Charsets.UTF_8), "dd-pair$nonceR$nonceD")

    fun relayMac(key: ByteArray, nonceD: String, nonceR: String): String = hex(hmac(key, "r$nonceD$nonceR"))

    fun deviceMac(key: ByteArray, nonceR: String, nonceD: String): String = hex(hmac(key, "d$nonceR$nonceD"))

    fun hex(bytes: ByteArray): String {
        val s = StringBuilder(bytes.size * 2)
        for (b in bytes) s.append(String.format("%02x", b.toInt() and 0xff))
        return s.toString()
    }

    // Constant-time comparison of two hex strings.
    fun same(a: String?, b: String?): Boolean {
        if (a == null || b == null || a.length != b.length) return false
        var diff = 0
        for (i in a.indices) diff = diff or (a[i].code xor b[i].code)
        return diff == 0
    }

    fun notify(id: String, name: String, port: Int, target: String, pairing: Boolean): String =
        "NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nCACHE-CONTROL: max-age=10\r\nNT: $NT\r\nNTS: ssdp:alive\r\n" +
            "USN: uuid:$id::$NT\r\nX-DD-ID: $id\r\nX-DD-NAME: ${headerSafe(name)}\r\nX-DD-PORT: $port\r\n" +
            "X-DD-TARGET: $target\r\nX-DD-PAIRING: ${if (pairing) 1 else 0}\r\n\r\n"

    private fun headerSafe(value: String) = value.replace('\r', ' ').replace('\n', ' ').trim().take(64)
}
