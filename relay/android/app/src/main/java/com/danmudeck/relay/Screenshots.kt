package com.danmudeck.relay

import android.content.ContentValues
import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.util.Base64
import java.util.concurrent.ConcurrentHashMap

// Screenshots sent from the console (弹幕舱 > 已保存的截图 > 传到手机). They are kept
// in the app's private files/screenshots until the user saves one to the gallery.
object Screenshots {
    const val MAX_BYTES = 64 * 1024 * 1024
    private lateinit var dir: File
    // Log bundles (弹幕舱 > 设置 > 导出诊断日志) are kept apart from pictures.
    lateinit var logDir: File
        private set
    private val incoming = ConcurrentHashMap<String, Incoming>()

    private class Incoming(val file: File, val name: String, val size: Int, val title: String, val from: String, val dir: File) {
        val out = FileOutputStream(file)
        var received = 0
    }

    data class Shot(val file: File, val title: String, val from: String, val time: Long, val isLog: Boolean = false)

    fun init(context: Context) {
        dir = File(context.filesDir, "screenshots").apply { mkdirs() }
        logDir = File(context.filesDir, "logs").apply { mkdirs() }
    }

    fun list(): List<Shot> = list(dir)

    fun logs(): List<Shot> = list(logDir).map { it.copy(isLog = true) }

    private fun list(dir: File): List<Shot> = (dir.listFiles() ?: emptyArray())
        .filter { it.isFile && !it.name.endsWith(".json") && !it.name.endsWith(".part") }
        .map { f ->
            val meta = try { JSONObject(File(dir, f.name + ".json").readText()) } catch (e: Exception) { JSONObject() }
            Shot(f, meta.optString("title"), meta.optString("from"), meta.optLong("received", f.lastModified()))
        }
        .sortedByDescending { it.time }

    fun delete(shot: Shot) {
        shot.file.delete()
        File(shot.file.parentFile, shot.file.name + ".json").delete()
    }

    private fun safeName(name: String, log: Boolean): String {
        val clean = name.replace(Regex("[^0-9A-Za-z._-]"), "_").trim('.').take(80)
        return if (clean.isEmpty() || !clean.contains('.')) "DanmuDeck_${System.currentTimeMillis()}" + (if (log) ".zip" else ".png") else clean
    }

    // ---- receiving (WebSocket thread) ---------------------------------

    fun begin(peer: Peer, m: JSONObject): Boolean {
        val size = m.optInt("size", -1)
        if (size <= 0 || size > MAX_BYTES) return false
        val key = peer.deviceId + "/" + m.optInt("id")
        incoming.remove(key)?.let { try { it.out.close(); it.file.delete() } catch (e: Exception) { } }
        val log = m.optString("kind") == "log"
        val target = if (log) logDir else dir
        incoming[key] = Incoming(File(target, "${System.nanoTime()}.part"), safeName(m.optString("name"), log), size, m.optString("title"), peer.name, target)
        return true
    }

    fun chunk(peer: Peer, m: JSONObject): Boolean {
        val item = incoming[peer.deviceId + "/" + m.optInt("id")] ?: return false
        return try {
            val bytes = Base64.getDecoder().decode(m.optString("data"))
            item.received += bytes.size
            if (item.received > item.size) throw IllegalStateException("too large")
            item.out.write(bytes)
            true
        } catch (e: Exception) {
            abort(peer, m.optInt("id"))
            false
        }
    }

    // Returns the saved shot, or null when the transfer was incomplete.
    fun end(peer: Peer, m: JSONObject): Shot? {
        val item = incoming.remove(peer.deviceId + "/" + m.optInt("id")) ?: return null
        return try {
            item.out.close()
            if (item.received != item.size) { item.file.delete(); return null }
            var target = File(item.dir, item.name)
            if (target.exists()) target = File(item.dir, item.name.substringBeforeLast('.') + "_" + System.currentTimeMillis() % 100000 + "." + item.name.substringAfterLast('.'))
            if (!item.file.renameTo(target)) { item.file.delete(); return null }
            val now = System.currentTimeMillis()
            File(item.dir, target.name + ".json").writeText(JSONObject().put("title", item.title).put("from", item.from).put("received", now).toString())
            Shot(target, item.title, item.from, now, item.dir == logDir)
        } catch (e: Exception) {
            item.file.delete()
            null
        }
    }

    fun abort(peer: Peer, id: Int) {
        incoming.remove(peer.deviceId + "/" + id)?.let { try { it.out.close() } catch (e: Exception) { }; it.file.delete() }
    }

    fun abortAll(peer: Peer) {
        for (key in incoming.keys.filter { it.startsWith(peer.deviceId + "/") }) incoming.remove(key)?.let {
            try { it.out.close() } catch (e: Exception) { }
            it.file.delete()
        }
    }

    // ---- display / export ---------------------------------------------

    fun thumbnail(file: File, width: Int): Bitmap? {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeFile(file.path, bounds)
        var sample = 1
        while (bounds.outWidth / (sample * 2) >= width) sample *= 2
        return BitmapFactory.decodeFile(file.path, BitmapFactory.Options().apply { inSampleSize = sample })
    }

    // Pictures/DanmuDeck in the system gallery.
    fun saveToGallery(context: Context, shot: Shot): Boolean = try {
        val mime = if (shot.file.name.endsWith(".jpg", true) || shot.file.name.endsWith(".jpeg", true)) "image/jpeg" else "image/png"
        if (Build.VERSION.SDK_INT >= 29) {
            val values = ContentValues().apply {
                put(MediaStore.Images.Media.DISPLAY_NAME, shot.file.name)
                put(MediaStore.Images.Media.MIME_TYPE, mime)
                put(MediaStore.Images.Media.RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/DanmuDeck")
                put(MediaStore.Images.Media.IS_PENDING, 1)
            }
            val resolver = context.contentResolver
            val uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values) ?: throw IllegalStateException("insert")
            resolver.openOutputStream(uri)!!.use { out -> shot.file.inputStream().use { it.copyTo(out) } }
            values.clear()
            values.put(MediaStore.Images.Media.IS_PENDING, 0)
            resolver.update(uri, values, null, null)
        } else {
            @Suppress("DEPRECATION")
            val folder = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES), "DanmuDeck").apply { mkdirs() }
            val target = File(folder, shot.file.name)
            shot.file.copyTo(target, overwrite = true)
            android.media.MediaScannerConnection.scanFile(context, arrayOf(target.path), arrayOf(mime), null)
        }
        true
    } catch (e: Exception) {
        RelayHub.record("保存到相册失败：$e")
        false
    }
}
