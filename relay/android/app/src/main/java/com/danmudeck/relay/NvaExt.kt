package com.danmudeck.relay

import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.net.URLDecoder
import java.util.Base64
import java.util.zip.Inflater
import javax.crypto.Cipher
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.SecretKeySpec

// The phone's "_nva_ext_" payload (URI query or DIDL longDescription): AES-128-CBC
// with a fixed key/IV over deflated JSON, base64url-encoded; older clients send hex
// without deflate, or plain JSON. Same logic as NvaExt in CastReceiver.cs.
object NvaExt {
    private const val KEY = "1pzhA828t4i.6Oq@"

    fun decode(value: String?): JSONObject? {
        try {
            var text = (value ?: "").trim()
            if (text.isEmpty()) return null
            if (text.contains('%')) text = URLDecoder.decode(text, "UTF-8")
            if (text.startsWith("{")) return JSONObject(text)
            for (cipher in listOf(base64Url(text), hex(text))) {
                val plain = decrypt(cipher) ?: continue
                for (candidate in listOf(inflate(plain), plain))
                    if (candidate != null && candidate.isNotEmpty() && candidate[0] == '{'.code.toByte())
                        return JSONObject(String(candidate, Charsets.UTF_8))
            }
        } catch (e: Exception) { }
        return null
    }

    // Bilibili cast URLs carry the video identity in nva_ext.content.
    fun contentFromUrl(url: String?): JSONObject? {
        val match = Regex("[?&](?:_nva_ext_|nva_ext)=([^&#]+)").find(url ?: "") ?: return null
        return try { content(decode(URLDecoder.decode(match.groupValues[1], "UTF-8"))) } catch (e: Exception) { null }
    }

    // The identity sits in "content" (or at the top level of older payloads).
    fun content(ext: JSONObject?): JSONObject? {
        if (ext == null) return null
        val content = ext.optJSONObject("content") ?: ext
        for (key in listOf("aid", "avid", "epid", "epId", "ep_id", "eid", "roomId", "room_id")) {
            val v = content.opt(key)?.toString()?.toLongOrNull()
            if (v != null && v > 0) return content
        }
        return null
    }

    private fun base64Url(text: String): ByteArray? = try {
        val s = StringBuilder()
        for (c in text) if (!c.isWhitespace()) s.append(if (c == '-') '+' else if (c == '_') '/' else c)
        while (s.length % 4 != 0) s.append('=')
        Base64.getDecoder().decode(s.toString())
    } catch (e: Exception) { null }

    private fun hex(text: String): ByteArray? {
        if (text.length % 2 != 0) return null
        return try { ByteArray(text.length / 2) { i -> text.substring(i * 2, i * 2 + 2).toInt(16).toByte() } } catch (e: Exception) { null }
    }

    private fun decrypt(cipher: ByteArray?): ByteArray? {
        if (cipher == null || cipher.isEmpty() || cipher.size % 16 != 0) return null
        return try {
            val key = KEY.toByteArray(Charsets.UTF_8)
            val c = Cipher.getInstance("AES/CBC/PKCS5Padding")
            c.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), IvParameterSpec(key))
            c.doFinal(cipher)
        } catch (e: Exception) { null }
    }

    // Raw deflate, or zlib-wrapped (0x78 header).
    private fun inflate(data: ByteArray): ByteArray? {
        if (data.size < 2) return null
        val zlib = data[0] == 0x78.toByte() && ((data[0].toInt() and 0xff) * 256 + (data[1].toInt() and 0xff)) % 31 == 0
        return try {
            val inflater = Inflater(!zlib)
            inflater.setInput(data)
            val out = ByteArrayOutputStream()
            val buf = ByteArray(4096)
            while (!inflater.finished()) {
                val n = inflater.inflate(buf)
                if (n == 0 && (inflater.needsInput() || inflater.needsDictionary())) break
                out.write(buf, 0, n)
            }
            inflater.end()
            out.toByteArray().takeIf { it.isNotEmpty() }
        } catch (e: Exception) { null }
    }
}
