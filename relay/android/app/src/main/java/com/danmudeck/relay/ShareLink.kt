package com.danmudeck.relay

import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

// Text shared from the 哔哩哔哩 app ("【标题】 https://b23.tv/xxxx") → a Play command
// the console understands (bvid / aid / epId / roomId, same fields as NVA Play).
object ShareLink {
    private val bv = Regex("BV[0-9A-Za-z]{10}")
    private val av = Regex("(?i)(?:^|[^0-9A-Za-z])av(\\d{1,12})(?![0-9])")
    private val ep = Regex("(?i)(?:^|[^0-9A-Za-z/])ep(\\d{1,12})(?![0-9])|/bangumi/play/ep(\\d{1,12})")
    private val ss = Regex("(?i)/bangumi/play/ss(\\d{1,12})|(?:^|[^0-9A-Za-z])ss(\\d{1,12})(?![0-9])")
    private val room = Regex("live\\.bilibili\\.com/(?:h5/)?(\\d{1,12})")
    private val short = Regex("https?://(?:b23\\.tv|bili2233\\.cn|bili22\\.cn|bili33\\.cn|bili23\\.cn)/[0-9A-Za-z]+")
    private val title = Regex("【(.+?)】")

    sealed class Result {
        data class Play(val params: JSONObject, val label: String) : Result()
        data class Unsupported(val label: String) : Result()
        object NotFound : Result()
    }

    // Network: short links are followed (call off the main thread).
    fun resolve(text: String): Result {
        var source = text
        short.find(text)?.let { m -> follow(m.value)?.let { source = "$text $it" } }
        return parse(source, title.find(text)?.groupValues?.get(1) ?: "")
    }

    fun parse(text: String, name: String = ""): Result {
        val params = JSONObject()
        if (name.isNotBlank()) params.put("title", name)
        room.find(text)?.let { return Result.Play(params.put("roomId", it.groupValues[1].toLong()), "直播间 ${it.groupValues[1]}") }
        ep.find(text)?.let { m ->
            val id = m.groupValues.drop(1).firstOrNull { it.isNotEmpty() } ?: return@let
            return Result.Play(params.put("epId", id.toLong()), "ep$id")
        }
        bv.find(text)?.let { return Result.Play(params.put("bvid", it.value), it.value) }
        av.find(text)?.let { return Result.Play(params.put("aid", it.groupValues[1].toLong()), "av${it.groupValues[1]}") }
        ss.find(text)?.let { m ->
            val id = m.groupValues.drop(1).firstOrNull { it.isNotEmpty() } ?: return@let
            return Result.Unsupported("ss$id")
        }
        return Result.NotFound
    }

    // b23.tv answers 302 to the full bilibili.com URL.
    private fun follow(start: String): String? {
        var url = start
        repeat(5) {
            val c = URL(url).openConnection() as HttpURLConnection
            try {
                c.instanceFollowRedirects = false
                c.connectTimeout = 6000
                c.readTimeout = 6000
                c.setRequestProperty("User-Agent", "Mozilla/5.0 (Linux; Android 14) DanmuDeckRelay")
                val code = c.responseCode
                val location = c.getHeaderField("Location")
                if (code !in 300..399 || location.isNullOrBlank()) return if (url == start) null else url
                url = URL(URL(url), location).toString()
                if (bv.containsMatchIn(url) || room.containsMatchIn(url) || url.contains("/bangumi/")) return url
            } catch (e: Exception) {
                return if (url == start) null else url
            } finally {
                c.disconnect()
            }
        }
        return url
    }
}
