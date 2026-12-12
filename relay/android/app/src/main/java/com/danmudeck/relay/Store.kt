package com.danmudeck.relay

import android.content.Context
import android.content.SharedPreferences
import android.os.Build
import android.provider.Settings
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.security.SecureRandom
import java.util.UUID

data class Pairing(val deviceId: String, val name: String, val platform: String, val key: ByteArray, val pairedAt: Long)

// App-private settings. Pairing keys live in the app's private storage (no backup).
object Store {
    private lateinit var prefs: SharedPreferences
    private lateinit var appContext: Context

    fun init(context: Context) {
        appContext = context.applicationContext
        prefs = appContext.getSharedPreferences("relay", Context.MODE_PRIVATE)
    }

    val relayId: String
        get() = prefs.getString("relayId", null) ?: UUID.randomUUID().toString().replace("-", "").also {
            prefs.edit().putString("relayId", it).apply()
        }

    // The phone 哔哩哔哩 app offers official cast only to a TV-style UDN ("XY" + 35 [0-9A-Z]).
    val tvUuid: String
        get() = prefs.getString("tvUuid", null) ?: run {
            val alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"
            val random = SecureRandom()
            val s = StringBuilder("XY")
            repeat(35) { s.append(alphabet[random.nextInt(alphabet.length)]) }
            s.toString().also { prefs.edit().putString("tvUuid", it).apply() }
        }

    val phoneName: String
        get() = try {
            Settings.Global.getString(appContext.contentResolver, Settings.Global.DEVICE_NAME)
        } catch (e: Exception) {
            null
        } ?: Build.MODEL ?: "Android"

    var serviceEnabled: Boolean
        get() = prefs.getBoolean("serviceEnabled", true)
        set(value) = prefs.edit().putBoolean("serviceEnabled", value).apply()

    // The user opened the vendor auto-start settings once (we cannot read that state back).
    var autoStartVisited: Boolean
        get() = prefs.getBoolean("autoStartVisited", false)
        set(value) = prefs.edit().putBoolean("autoStartVisited", value).apply()

    var welcomed: Boolean
        get() = prefs.getBoolean("welcomed", false)
        set(value) = prefs.edit().putBoolean("welcomed", value).apply()

    @Synchronized
    fun pairings(): List<Pairing> {
        val text = prefs.getString("pairings", null) ?: return emptyList()
        return try {
            val array = JSONArray(text)
            (0 until array.length()).map { i ->
                val o = array.getJSONObject(i)
                Pairing(o.getString("deviceId"), o.optString("name"), o.optString("platform"),
                    Base64.decode(o.getString("key"), Base64.NO_WRAP), o.optLong("pairedAt"))
            }
        } catch (e: Exception) {
            emptyList()
        }
    }

    fun pairing(deviceId: String) = pairings().firstOrNull { it.deviceId == deviceId }

    @Synchronized
    fun savePairing(p: Pairing) {
        val list = pairings().filter { it.deviceId != p.deviceId } + p
        write(list)
    }

    @Synchronized
    fun rename(deviceId: String, name: String) {
        val list = pairings().map { if (it.deviceId == deviceId && name.isNotBlank()) it.copy(name = name) else it }
        write(list)
    }

    @Synchronized
    fun removePairing(deviceId: String) = write(pairings().filter { it.deviceId != deviceId })

    private fun write(list: List<Pairing>) {
        val array = JSONArray()
        for (p in list) array.put(JSONObject().put("deviceId", p.deviceId).put("name", p.name).put("platform", p.platform)
            .put("key", Base64.encodeToString(p.key, Base64.NO_WRAP)).put("pairedAt", p.pairedAt))
        prefs.edit().putString("pairings", array.toString()).apply()
    }
}
