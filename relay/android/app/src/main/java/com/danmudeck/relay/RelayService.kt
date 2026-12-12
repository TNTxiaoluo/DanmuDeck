package com.danmudeck.relay

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import java.net.DatagramPacket
import java.net.InetAddress
import java.net.MulticastSocket
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit

// Foreground service: keeps the WebSocket server, the 「我的小电视」 receiver and the
// discovery announcements alive while the phone is idle. Without the multicast
// and Wi-Fi locks Android freezes the sockets in the background and the phone
// app's cast times out.
class RelayService : Service() {
    companion object {
        private const val CHANNEL = "relay"
        private const val NOTIFICATION_ID = 1

        fun start(context: Context) {
            Store.serviceEnabled = true
            ContextCompat.startForegroundService(context, Intent(context, RelayService::class.java))
        }

        fun stop(context: Context) {
            Store.serviceEnabled = false
            context.stopService(Intent(context, RelayService::class.java))
        }
    }

    private var multicastLock: WifiManager.MulticastLock? = null
    private var wifiLock: WifiManager.WifiLock? = null
    private var server: RelayServer? = null
    private var receiver: NvaReceiver? = null
    private var announcer: ScheduledExecutorService? = null
    private var announceSocket: MulticastSocket? = null
    private val listener: () -> Unit = { updateNotification() }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(NotificationChannel(CHANNEL, getString(R.string.channel_name), NotificationManager.IMPORTANCE_LOW))
        ServiceCompat.startForeground(this, NOTIFICATION_ID, notification(),
            if (Build.VERSION.SDK_INT >= 29) ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE else 0)
        val wifi = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
        multicastLock = wifi.createMulticastLock("danmudeck-relay").apply { setReferenceCounted(false); acquire() }
        @Suppress("DEPRECATION")
        wifiLock = wifi.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "danmudeck-relay").apply { setReferenceCounted(false); acquire() }
        RelayHub.failure = null
        val nva = NvaReceiver()
        receiver = nva
        RelayHub.onOnlineChanged = { online -> nva.setAdvertising(online) }
        RelayHub.onScreenshot = { shot -> notifyScreenshot(shot) }
        nva.start()
        server = RelayServer(Protocol.WS_PORT).also { it.start() }
        announcer = Executors.newSingleThreadScheduledExecutor().also { it.scheduleWithFixedDelay({ announce() }, 0, 3, TimeUnit.SECONDS) }
        RelayHub.running = true
        RelayHub.addListener(listener)
        RelayHub.record("服务已启动 ${NvaReceiver.localIp() ?: ""}")
        RelayHub.changed()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int = START_STICKY

    override fun onDestroy() {
        RelayHub.removeListener(listener)
        RelayHub.running = false
        RelayHub.onOnlineChanged = null
        RelayHub.onScreenshot = null
        announcer?.shutdownNow()
        try { announceSocket?.close() } catch (e: Exception) { }
        try { server?.stop(500) } catch (e: Exception) { }
        RelayHub.peers.clear()
        receiver?.stop()
        multicastLock?.let { if (it.isHeld) it.release() }
        wifiLock?.let { if (it.isHeld) it.release() }
        RelayHub.record("服务已停止")
        RelayHub.changed()
        super.onDestroy()
    }

    // NOTIFY to the SSDP group every 3 s: consoles only listen to multicast
    // (retail Xbox drops inbound unicast), then connect out to the WebSocket.
    private fun announce() {
        try {
            val ip = NvaReceiver.localIp() ?: return
            RelayHub.localIp = ip
            val socket = announceSocket ?: MulticastSocket().also {
                NvaReceiver.iface(ip)?.let { ni -> it.networkInterface = ni }
                it.timeToLive = 4
                announceSocket = it
            }
            val target = RelayHub.pairingTarget
            val text = Protocol.notify(Store.relayId, Store.phoneName, Protocol.WS_PORT, target ?: "any", target != null)
            val bytes = text.toByteArray(Charsets.UTF_8)
            socket.send(DatagramPacket(bytes, bytes.size, InetAddress.getByName("239.255.255.250"), 1900))
        } catch (e: Exception) {
            try { announceSocket?.close() } catch (x: Exception) { }
            announceSocket = null
        }
    }

    private fun notification(): Notification {
        val online = RelayHub.onlinePeers()
        val text = when {
            RelayHub.pairingTarget != null -> getString(R.string.notification_pairing)
            online.isEmpty() -> getString(R.string.notification_waiting)
            else -> getString(R.string.notification_online, online.joinToString("、") { it.name })
        }
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        return NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_cast)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(text)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(open)
            .build()
    }

    private fun notifyScreenshot(shot: Screenshots.Shot) {
        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(NotificationChannel("screenshots", getString(R.string.channel_screenshots), NotificationManager.IMPORTANCE_DEFAULT))
        val open = PendingIntent.getActivity(this, 1, Intent(this, ScreenshotsActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val builder = NotificationCompat.Builder(this, "screenshots")
            .setSmallIcon(R.drawable.ic_image)
            .setContentTitle(getString(R.string.screenshot_received, shot.from))
            .setContentText(shot.title.ifBlank { shot.file.name })
            .setAutoCancel(true)
            .setContentIntent(open)
        Screenshots.thumbnail(shot.file, 512)?.let { builder.setLargeIcon(it).setStyle(NotificationCompat.BigPictureStyle().bigPicture(it).bigLargeIcon(null as android.graphics.Bitmap?)) }
        try { manager.notify(1000 + (shot.time % 1000).toInt(), builder.build()) } catch (e: SecurityException) { }
    }

    private fun updateNotification() {
        try { getSystemService(NotificationManager::class.java).notify(NOTIFICATION_ID, notification()) } catch (e: Exception) { }
    }
}
