package com.danmudeck.relay

import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.net.URI
import java.text.SimpleDateFormat
import java.util.Collections
import java.util.Date
import java.util.Locale
import java.util.TimeZone
import java.util.UUID
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

// The 「我的小电视」 cast target the phone 哔哩哔哩 app sees: SSDP on udp/1900, UPnP
// description and SOAP on tcp/9958, and NVA control connections. Commands are not
// played here; they are forwarded to the paired console (RelayHub.sendCommand) and
// its status is reported back to the phone. Port of src/BiliXbox/Services/CastReceiver.cs.
class NvaReceiver {
    companion object {
        const val HTTP_PORT = 9958
        const val DEVICE_NAME = "我的小电视"
        private const val NVA = "urn:app-bilibili-com:service:NirvanaControl:3"
        private const val SERVER = "Linux/3.0.0, UPnP/1.0, Platinum/1.0.5.13"
        private const val GROUP = "239.255.255.250"

        fun localIp(): String? {
            var best: String? = null
            try {
                for (n in Collections.list(NetworkInterface.getNetworkInterfaces())) {
                    if (!n.isUp || n.isLoopback) continue
                    for (a in Collections.list(n.inetAddresses)) if (a is Inet4Address && !a.isLoopbackAddress) {
                        if (n.name.startsWith("wlan") || n.name.startsWith("eth")) return a.hostAddress
                        if (best == null) best = a.hostAddress
                    }
                }
            } catch (e: Exception) { }
            return best
        }

        fun iface(ip: String?): NetworkInterface? = try { NetworkInterface.getByInetAddress(InetAddress.getByName(ip)) } catch (e: Exception) { null }

        private fun date(): String {
            val f = SimpleDateFormat("EEE, dd MMM yyyy HH:mm:ss 'GMT'", Locale.US)
            f.timeZone = TimeZone.getTimeZone("GMT")
            return f.format(Date())
        }

        private fun xmlValue(xml: String?, name: String): String {
            val local = name.substringAfter(':')
            val m = Regex("<(?:\\w+:)?${Regex.escape(local)}(?:\\s[^>]*)?>(.*?)</(?:\\w+:)?${Regex.escape(local)}>", RegexOption.DOT_MATCHES_ALL).find(xml ?: "")
            return m?.groupValues?.get(1)?.trim() ?: ""
        }

        private fun htmlDecode(s: String) = s.replace("&lt;", "<").replace("&gt;", ">").replace("&quot;", "\"").replace("&apos;", "'").replace("&amp;", "&")

        private fun clock(seconds: Double): String {
            val t = if (seconds.isNaN() || seconds < 0) 0L else seconds.toLong()
            return String.format(Locale.US, "%02d:%02d:%02d", t / 3600, (t / 60) % 60, t % 60)
        }
    }

    private val uuid = Store.tvUuid
    private val pool = Executors.newCachedThreadPool()
    private var timer: ScheduledExecutorService? = null
    private val sessions = CopyOnWriteArrayList<Session>()
    @Volatile private var ssdp: MulticastSocket? = null
    @Volatile private var http: ServerSocket? = null
    @Volatile private var stopped = false
    @Volatile private var advertising = false
    @Volatile private var ip: String? = null
    private var ticks = 0
    private var lastState = -1
    @Volatile private var pendingUri: String? = null
    @Volatile private var pendingTitle: String? = null
    @Volatile private var pendingContent: JSONObject? = null

    fun start() {
        ip = localIp()
        RelayHub.localIp = ip
        pool.execute { ssdpLoop() }
        pool.execute { httpLoop() }
        timer = Executors.newSingleThreadScheduledExecutor().also { it.scheduleWithFixedDelay({ tick() }, 1, 1, TimeUnit.SECONDS) }
    }

    fun stop() {
        stopped = true
        if (advertising) notify("ssdp:byebye")
        advertising = false
        timer?.shutdownNow()
        try { ssdp?.close() } catch (e: Exception) { }
        try { http?.close() } catch (e: Exception) { }
        for (s in sessions) s.close()
        sessions.clear()
        pool.shutdownNow()
    }

    // Advertise only while a paired console is online, so the phone never lists a dead TV.
    fun setAdvertising(on: Boolean) {
        if (advertising == on) return
        advertising = on
        RelayHub.record(if (on) "开始广播「$DEVICE_NAME」" else "停止广播「$DEVICE_NAME」")
        pool.execute {
            notify(if (on) "ssdp:alive" else "ssdp:byebye")
            if (!on) { for (s in sessions) s.close(); sessions.clear() }
        }
    }

    // ------------------------------------------------------------------ SSDP

    private fun entries(): List<Pair<String, String>> {
        val d = "uuid:$uuid"
        val list = mutableListOf("upnp:rootdevice" to "$d::upnp:rootdevice", d to d)
        for (t in listOf("urn:schemas-upnp-org:device:MediaRenderer:1", "urn:schemas-upnp-org:service:AVTransport:1",
                "urn:schemas-upnp-org:service:RenderingControl:1", "urn:schemas-upnp-org:service:ConnectionManager:1", NVA))
            list.add(t to "$d::$t")
        return list
    }

    private fun location() = "http://$ip:$HTTP_PORT/description.xml"

    private fun ssdpLoop() {
        try {
            val s = MulticastSocket(null)
            s.reuseAddress = true
            s.bind(InetSocketAddress(1900))
            val ni = iface(ip)
            if (ni != null) { s.joinGroup(InetSocketAddress(GROUP, 1900), ni); s.networkInterface = ni } else @Suppress("DEPRECATION") s.joinGroup(InetAddress.getByName(GROUP))
            @Suppress("DEPRECATION") s.loopbackMode = false // false = loopback enabled: the 哔哩哔哩 app on this phone must see us
            ssdp = s
            val buf = ByteArray(4096)
            while (!stopped) {
                val p = DatagramPacket(buf, buf.size)
                s.receive(p)
                val text = String(p.data, 0, p.length, Charsets.UTF_8)
                if (!advertising || !text.regionMatches(0, "M-SEARCH", 0, 8, ignoreCase = true)) continue
                val st = Regex("(?im)^ST:\\s*(.+?)\\s*$").find(text)?.groupValues?.get(1) ?: continue
                val all = entries()
                val answers = all.filter { st == "ssdp:all" || it.first == st }.toMutableList()
                if (answers.isEmpty() && st.contains("NirvanaControl")) answers.add(all.last())
                if (answers.isEmpty()) continue
                ip = localIp() ?: ip
                DatagramSocket().use { r ->
                    for (e in answers) {
                        val msg = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nDATE: ${date()}\r\nEXT:\r\nLOCATION: ${location()}\r\nSERVER: $SERVER\r\n" +
                            "ST: ${if (st == "ssdp:all") e.first else st}\r\nUSN: ${e.second}\r\nBOOTID.UPNP.ORG: 1\r\nCONFIGID.UPNP.ORG: 1\r\n\r\n"
                        val b = msg.toByteArray(Charsets.UTF_8)
                        r.send(DatagramPacket(b, b.size, p.address, p.port))
                    }
                }
            }
        } catch (e: Exception) {
            if (!stopped) { RelayHub.failure = "局域网发现端口（1900）被占用，手机可能搜不到"; RelayHub.record("SSDP 失败：$e"); RelayHub.changed() }
        }
    }

    private fun notify(nts: String) {
        val s = ssdp ?: return
        if (ip == null) return
        try {
            for (e in entries()) {
                val msg = "NOTIFY * HTTP/1.1\r\nHOST: $GROUP:1900\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: ${location()}\r\nNT: ${e.first}\r\nNTS: $nts\r\n" +
                    "SERVER: $SERVER\r\nUSN: ${e.second}\r\nBOOTID.UPNP.ORG: 1\r\nCONFIGID.UPNP.ORG: 1\r\n\r\n"
                val b = msg.toByteArray(Charsets.UTF_8)
                s.send(DatagramPacket(b, b.size, InetAddress.getByName(GROUP), 1900))
            }
        } catch (e: Exception) { }
    }

    // ------------------------------------------------------------ HTTP / NVA

    private fun httpLoop() {
        try {
            val ss = ServerSocket()
            ss.reuseAddress = true
            ss.bind(InetSocketAddress(HTTP_PORT))
            http = ss
            while (!stopped) {
                val c = ss.accept()
                pool.execute { connection(c) }
            }
        } catch (e: Exception) {
            if (!stopped) { RelayHub.failure = "端口 $HTTP_PORT 无法监听"; RelayHub.record("HTTP 失败：$e") }
        }
    }

    private fun readHead(input: InputStream): String? {
        val b = ByteArrayOutputStream()
        while (b.size() < 16384) {
            val x = input.read()
            if (x < 0) return null
            b.write(x)
            val a = b.toByteArray()
            val n = a.size
            if (n >= 4 && a[n - 4] == '\r'.code.toByte() && a[n - 3] == '\n'.code.toByte() && a[n - 2] == '\r'.code.toByte() && a[n - 1] == '\n'.code.toByte())
                return String(a, 0, n - 4, Charsets.UTF_8)
        }
        return null
    }

    private fun connection(c: Socket) {
        var session: Session? = null
        try {
            val input = BufferedInputStream(c.getInputStream())
            val out = c.getOutputStream()
            val head = readHead(input) ?: return
            val lines = head.split("\r\n")
            val first = lines[0].split(" ")
            if (first.size < 3) return
            val headers = HashMap<String, String>()
            for (line in lines.drop(1)) { val k = line.indexOf(':'); if (k > 0) headers[line.substring(0, k).trim().uppercase(Locale.US)] = line.substring(k + 1).trim() }
            val method = first[0].uppercase(Locale.US)
            val path = first[1]
            if ((method == "SETUP" || method == "RESTORE" || method == "STARTRESTORE") && first[2].uppercase(Locale.US).startsWith("NVA/")) {
                val id = headers["SESSION"]?.takeIf { it.isNotBlank() } ?: UUID.randomUUID().toString().replace("-", "")
                synchronized(out) {
                    out.write(("NVA/1.0 200 OK\r\nNvaVersion: 1\r\nSession: $id\r\nConnection: Keep-Alive\r\nUUID: $uuid\r\nDate: ${date()}\r\n" +
                        "Content-Length: 0\r\nServer: $SERVER\r\n\r\n").toByteArray(Charsets.UTF_8))
                    out.flush()
                }
                val s = Session(DataInputStream(input), out, c.inetAddress.hostAddress ?: "")
                session = s
                sessions.add(s)
                RelayHub.record("手机已连接投屏（${s.remote}）")
                if (method == "RESTORE") sendState(s)
                s.run()
                return
            }
            var body = ""
            headers["CONTENT-LENGTH"]?.trim()?.toIntOrNull()?.let { n ->
                val b = ByteArray(n.coerceIn(0, 1 shl 20))
                var r = 0
                while (r < b.size) { val k = input.read(b, r, b.size - r); if (k <= 0) break; r += k }
                body = String(b, 0, r, Charsets.UTF_8)
            }
            handleHttp(out, method, path, headers, body)
        } catch (e: Exception) {
        } finally {
            if (session != null) { sessions.remove(session); session.close(); RelayHub.record("手机投屏连接已断开") }
            try { c.close() } catch (e: Exception) { }
        }
    }

    private fun write(out: OutputStream, text: String, body: ByteArray? = null) {
        synchronized(out) {
            out.write(text.toByteArray(Charsets.UTF_8))
            if (body != null) out.write(body)
            out.flush()
        }
    }

    private fun handleHttp(out: OutputStream, method: String, path: String, headers: Map<String, String>, body: String) {
        val route = path.substringBefore('?')
        if (method == "SUBSCRIBE" || method == "UNSUBSCRIBE") {
            val sid = headers["SID"] ?: "uuid:${UUID.randomUUID()}"
            write(out, "HTTP/1.1 200 OK\r\nSID: $sid\r\nTIMEOUT: Second-1800\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
            return
        }
        var xml: String? = null
        if (method == "GET" || method == "HEAD") {
            xml = when (route) {
                "/description.xml" -> description()
                "/dlna/NirvanaControl.xml" -> scpd(listOf("GetAppInfo|>PackageName>AppKey>Signature>CurrentSignedIn", "SetDanmakuSwitch|DesiredSwitch", "GetPlayInfo|Params>Content",
                    "GetAccountInfo|>VipInfo", "SwitchQuality|Qn", "Play", "Pause", "Stop", "Seek|Target", "SetSpeed|Speed"))
                "/dlna/AVTransport.xml" -> scpd(listOf("SetAVTransportURI", "GetTransportInfo", "GetPositionInfo", "GetMediaInfo", "Play", "Pause", "Stop", "Seek"))
                "/dlna/RenderingControl.xml" -> scpd(listOf("GetVolume", "SetVolume", "GetMute", "SetMute"))
                "/dlna/ConnectionManager.xml" -> scpd(listOf("GetProtocolInfo", "GetCurrentConnectionIDs", "GetCurrentConnectionInfo"))
                else -> null
            }
        } else if (method == "POST" && route.endsWith("/action")) {
            xml = soap(route, (headers["SOAPACTION"] ?: "").trim('"'), body)
        }
        if (xml == null) { write(out, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); return }
        val b = xml.toByteArray(Charsets.UTF_8)
        write(out, "HTTP/1.1 200 OK\r\nContent-Type: text/xml; charset=\"utf-8\"\r\nContent-Length: ${b.size}\r\nServer: $SERVER\r\nEXT:\r\nConnection: close\r\n\r\n",
            if (method == "HEAD") null else b)
    }

    // The phone lists us as "云视听小电视-<brand>-<UUID tail>": name the console we forward to.
    private fun description(): String {
        val brand = if (RelayHub.target()?.platform == "windows") "Windows" else "Xbox"
        val s = StringBuilder()
        for (v in listOf("AVTransport", "RenderingControl", "ConnectionManager"))
            s.append("<service><serviceType>urn:schemas-upnp-org:service:$v:1</serviceType><serviceId>urn:upnp-org:serviceId:$v</serviceId><controlURL>/$v/action</controlURL>" +
                "<eventSubURL>/$v/event</eventSubURL><SCPDURL>/dlna/$v.xml</SCPDURL></service>")
        s.append("<service><serviceType>$NVA</serviceType><serviceId>urn:app-bilibili-com:serviceId:NirvanaControl</serviceId>" +
            "<controlURL>/NirvanaControl/action</controlURL><eventSubURL>/NirvanaControl/event</eventSubURL><SCPDURL>/dlna/NirvanaControl.xml</SCPDURL></service>")
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<root xmlns:dlna=\"urn:schemas-dlna-org:device-1-0\" xmlns=\"urn:schemas-upnp-org:device-1-0\">" +
            "<specVersion><major>1</major><minor>0</minor></specVersion><device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType><UDN>uuid:$uuid</UDN>" +
            "<friendlyName>$DEVICE_NAME</friendlyName><manufacturer>Bilibili Inc.</manufacturer><manufacturerURL>https://bilibili.com/</manufacturerURL>" +
            "<modelDescription>云视听小电视</modelDescription><modelName>DanmuDeck Relay</modelName><modelNumber>1024</modelNumber><modelURL>https://app.bilibili.com/</modelURL>" +
            "<serialNumber>1024</serialNumber><X_brandName>$brand</X_brandName><hostVersion>25</hostVersion><ottVersion>106400</ottVersion><channelName>master</channelName>" +
            "<capability>254</capability><dlna:X_DLNADOC>DMR-1.50</dlna:X_DLNADOC><dlna:X_DLNACAP>playcontainer-1-0</dlna:X_DLNACAP><serviceList>$s</serviceList></device></root>"
    }

    private fun scpd(actions: List<String>): String {
        val s = StringBuilder()
        for (spec in actions) {
            val p = spec.split('|')
            val a = StringBuilder()
            if (p.size > 1) {
                val halves = p[1].split('>', limit = 2)
                for (n in halves[0].split(',')) if (n.isNotEmpty()) a.append(arg(n, "in"))
                if (halves.size > 1) for (n in halves[1].split('>')) if (n.isNotEmpty()) a.append(arg(n, "out"))
            }
            s.append("<action><name>${p[0]}</name><argumentList>$a</argumentList></action>")
        }
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\"><specVersion><major>1</major><minor>0</minor></specVersion><actionList>$s" +
            "</actionList><serviceStateTable><stateVariable sendEvents=\"no\"><name>A_ARG_TYPE_String</name><dataType>string</dataType></stateVariable></serviceStateTable></scpd>"
    }

    private fun arg(n: String, d: String) = "<argument><name>$n</name><direction>$d</direction><relatedStateVariable>A_ARG_TYPE_String</relatedStateVariable></argument>"

    private fun status(): JSONObject = RelayHub.status() ?: JSONObject().put("state", 7)

    private fun soap(route: String, soapAction: String, body: String): String {
        val service = route.trim('/').split('/')[0]
        val type = if (service == "NirvanaControl") NVA else "urn:schemas-upnp-org:service:$service:1"
        var action = soapAction.substringAfterLast('#')
        if (action.isEmpty()) action = Regex("<(?:\\w+:)?Body>\\s*<(?:\\w+:)?(\\w+)").find(body)?.groupValues?.get(1) ?: ""
        val st = status()
        val state = st.optInt("state", 7)
        var r = ""
        when (action) {
            "SetAVTransportURI" -> {
                val uri = htmlDecode(xmlValue(body, "CurrentURI"))
                val meta = htmlDecode(xmlValue(body, "CurrentURIMetaData"))
                pendingUri = uri
                pendingTitle = htmlDecode(xmlValue(meta, "dc:title"))
                pendingContent = NvaExt.contentFromUrl(uri) ?: NvaExt.content(NvaExt.decode(htmlDecode(xmlValue(meta, "upnp:longDescription"))))
                RelayHub.record("DLNA 地址：${try { URI(uri).host } catch (e: Exception) { "-" }}")
                val title = pendingTitle
                timer?.schedule({ if (pendingUri == uri) startPending(title) }, 1500, TimeUnit.MILLISECONDS)
            }
            "Play" -> if (pendingUri != null) startPending(pendingTitle) else command("Resume", JSONObject())
            "Pause" -> command("Pause", JSONObject())
            "Stop" -> command("Stop", JSONObject())
            "SetDanmakuSwitch" -> {
                val d = xmlValue(body, "DesiredSwitch").lowercase(Locale.US)
                command("SwitchDanmaku", JSONObject().put("open", d == "1" || d == "true" || d == "on" || d == "open"))
            }
            "SetSpeed" -> xmlValue(body, "Speed").toDoubleOrNull()?.takeIf { it > 0 }?.let { command("SwitchSpeed", JSONObject().put("speed", it)) }
            "Seek" -> {
                val t = xmlValue(body, "Target")
                val seconds = t.toDoubleOrNull() ?: t.split(':').takeIf { it.size == 3 }?.let { p ->
                    (p[0].toDoubleOrNull() ?: 0.0) * 3600 + (p[1].toDoubleOrNull() ?: 0.0) * 60 + (p[2].toDoubleOrNull() ?: 0.0)
                }
                if (seconds != null) command("Seek", JSONObject().put("seekTs", maxOf(0L, seconds.toLong())))
            }
            "GetAccountInfo" -> r = "<VipInfo>0</VipInfo>"
            "GetPlayInfo" -> r = "<Content></Content>"
            "GetTransportInfo" -> r = "<CurrentTransportState>" + when (state) { 4 -> "PLAYING"; 5 -> "PAUSED_PLAYBACK"; 3 -> "TRANSITIONING"; else -> "STOPPED" } +
                "</CurrentTransportState><CurrentTransportStatus>OK</CurrentTransportStatus><CurrentSpeed>1</CurrentSpeed>"
            "GetPositionInfo" -> r = "<Track>1</Track><TrackDuration>${clock(st.optDouble("duration", 0.0))}</TrackDuration><TrackMetaData></TrackMetaData><TrackURI></TrackURI>" +
                "<RelTime>${clock(st.optDouble("position", 0.0))}</RelTime><AbsTime>${clock(st.optDouble("position", 0.0))}</AbsTime><RelCount>2147483647</RelCount><AbsCount>2147483647</AbsCount>"
            "GetMediaInfo" -> r = "<NrTracks>1</NrTracks><MediaDuration>${clock(st.optDouble("duration", 0.0))}</MediaDuration><CurrentURI></CurrentURI><CurrentURIMetaData></CurrentURIMetaData>" +
                "<NextURI></NextURI><NextURIMetaData></NextURIMetaData><PlayMedium>NETWORK</PlayMedium><RecordMedium>NOT_IMPLEMENTED</RecordMedium><WriteStatus>NOT_IMPLEMENTED</WriteStatus>"
            "GetVolume" -> r = "<CurrentVolume>${st.optInt("volume", 50)}</CurrentVolume>"
            "GetMute" -> r = "<CurrentMute>0</CurrentMute>"
            "GetProtocolInfo" -> r = "<Source></Source><Sink>http-get:*:*:*</Sink>"
            "GetCurrentConnectionIDs" -> r = "<ConnectionIDs>0</ConnectionIDs>"
            "GetAppInfo" -> r = "<PackageName>com.xiaodianshi.tv.yst</PackageName><AppKey></AppKey><Signature></Signature><CurrentSignedIn>0</CurrentSignedIn>"
        }
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body><u:${action}Response xmlns:u=\"$type\">$r</u:${action}Response></s:Body></s:Envelope>"
    }

    private fun startPending(title: String?) {
        val uri = pendingUri
        val content = pendingContent
        pendingUri = null
        pendingContent = null
        if (uri.isNullOrBlank()) return
        if (content != null) {
            if (!content.has("title") && !title.isNullOrBlank()) content.put("title", title)
            command("Play", content)
        } else {
            command("PlayDirectUrl", JSONObject().put("url", uri).put("title", title ?: ""))
        }
    }

    private fun command(action: String, params: JSONObject) = RelayHub.sendCommand(action, params)

    // ------------------------------------------------------------- NVA session

    private fun onNvaCommand(session: Session, method: String, counter: Long, params: JSONObject) {
        RelayHub.record("NVA $method")
        if (method == "GetVolume") { session.result(counter, JSONObject().put("volume", status().optInt("volume", 50))); return }
        // Acknowledge first: the phone waits for the reply before it shows the remote screen.
        session.result(counter, null)
        when (method) {
            "Play" -> {
                lastState = -1
                resetExtras()
                broadcast("OnPlayState", JSONObject().put("playState", 3))
                command("Play", params)
            }
            "PlayUrl" -> {
                val url = params.optString("url")
                val content = NvaExt.contentFromUrl(url)
                if (content != null) { lastState = -1; command("Play", content) }
                else if (url.isNotEmpty()) command("PlayDirectUrl", JSONObject().put("url", url).put("title", params.optString("title")))
            }
            "SwitchQn" -> { command("SwitchQn", params); resetExtras() }
            "Pause", "Resume", "Stop", "Seek", "SetVolume" -> command(method, params)
            "SwitchDanmaku" -> {
                command(method, params)
                broadcast("OnDanmakuSwitch", JSONObject().put("open", params.optBoolean("open", true)))
            }
            "SwitchSpeed" -> command(method, params).thenAccept { reply -> if (reply != null) broadcast("SpeedChanged", reply) }
        }
    }

    private fun broadcast(action: String, content: JSONObject) { for (s in sessions) s.command(action, content) }

    private fun sendState(s: Session) {
        val st = status()
        val state = st.optInt("state", 7)
        if (state <= 0) return
        s.command("OnPlayState", JSONObject().put("playState", state))
        val duration = st.optDouble("duration", 0.0)
        if (duration > 0) s.command("OnProgress", JSONObject().put("duration", duration.toLong()).put("position", st.optDouble("position", 0.0).toLong()))
    }

    private fun tick() {
        try {
            if (stopped) return
            if (advertising && ++ticks % 10 == 0) notify("ssdp:alive")
            if (sessions.isEmpty()) return
            for (s in sessions) s.ping()
            val st = status()
            val state = st.optInt("state", 7)
            if (state > 0 && state != lastState) {
                lastState = state
                broadcast("OnPlayState", JSONObject().put("playState", state))
            }
            if (state == 4 || state == 5) {
                broadcast("OnProgress", JSONObject().put("duration", maxOf(0L, st.optDouble("duration", 0.0).toLong()))
                    .put("position", maxOf(0L, st.optDouble("position", 0.0).toLong())))
                broadcastExtras(st)
            }
        } catch (e: Exception) { }
    }

    private var sentQuality: String? = null
    private var sentEpisode: String? = null
    private var sentSpeed: Double? = null
    private var sentDanmaku: Boolean? = null

    private fun resetExtras() { sentQuality = null; sentEpisode = null; sentSpeed = null; sentDanmaku = null }

    // Kept in sync whenever they change on either side, so the phone's controls stay enabled.
    private fun broadcastExtras(st: JSONObject) {
        st.optJSONObject("episode")?.let { e -> val t = e.toString(); if (t != sentEpisode) { sentEpisode = t; broadcast("OnEpisodeSwitch", e) } }
        st.optJSONObject("quality")?.let { q -> val t = q.toString(); if (t != sentQuality) { sentQuality = t; broadcast("OnQnSwitch", q) } }
        if (st.has("speed") && !st.isNull("speed")) {
            val speed = st.optDouble("speed", 1.0)
            if (speed != sentSpeed) {
                sentSpeed = speed
                broadcast("SpeedChanged", JSONObject().put("currSpeed", speed).put("supportSpeedList", JSONArray(listOf(0.5, 0.75, 1.0, 1.25, 1.5, 2.0))))
            }
        }
        if (st.has("danmaku") && !st.isNull("danmaku")) {
            val open = st.optBoolean("danmaku", true)
            if (open != sentDanmaku) { sentDanmaku = open; broadcast("OnDanmakuSwitch", JSONObject().put("open", open)) }
        }
    }

    // NVA frames (big-endian):
    //   command  E0 nn <counter u32> 01 07 "Command" <len u8> <method> [<len u32> <json>]   nn = 2 or 3
    //   reply    C0 00 <counter u32>   |   C0 01 <counter u32> <len u32> <json>
    //   ping     E4 00 <counter u32>
    private inner class Session(private val input: DataInputStream, private val out: OutputStream, val remote: String) {
        private val counter = AtomicInteger()
        @Volatile private var closed = false

        fun run() {
            while (!closed) {
                val kind = input.readUnsignedByte()
                val count = input.readUnsignedByte()
                val ctr = input.readInt().toLong() and 0xffffffffL
                if (kind == 0xE4) continue
                if (kind == 0xC0) { if (count == 1) { val n = input.readInt(); input.readFully(ByteArray(n)) }; continue }
                if (kind != 0xE0) return
                input.readUnsignedByte()
                input.readFully(ByteArray(input.readUnsignedByte()))
                val mb = ByteArray(input.readUnsignedByte())
                input.readFully(mb)
                val method = String(mb, Charsets.UTF_8)
                var params = JSONObject()
                if (count == 3) {
                    val n = input.readInt()
                    if (n < 0 || n > 1 shl 20) return
                    val jb = ByteArray(n)
                    input.readFully(jb)
                    params = try { JSONObject(String(jb, Charsets.UTF_8)) } catch (e: Exception) { JSONObject() }
                }
                onNvaCommand(this, method, ctr, params)
            }
        }

        private fun u32(b: ByteArrayOutputStream, v: Long) { b.write((v shr 24).toInt()); b.write((v shr 16).toInt()); b.write((v shr 8).toInt()); b.write(v.toInt()) }

        private fun send(bytes: ByteArray) {
            if (closed) return
            try { synchronized(out) { out.write(bytes); out.flush() } } catch (e: Exception) { closed = true }
        }

        fun result(ctr: Long, json: JSONObject?) {
            val b = ByteArrayOutputStream()
            b.write(0xC0); b.write(if (json == null) 0 else 1); u32(b, ctr)
            if (json != null) { val j = json.toString().toByteArray(Charsets.UTF_8); u32(b, j.size.toLong()); b.write(j) }
            send(b.toByteArray())
        }

        fun ping() {
            val b = ByteArrayOutputStream()
            b.write(0xE4); b.write(0); u32(b, counter.incrementAndGet().toLong())
            send(b.toByteArray())
        }

        fun command(action: String, json: JSONObject?) {
            val b = ByteArrayOutputStream()
            val name = action.toByteArray(Charsets.US_ASCII)
            b.write(0xE0); b.write(if (json == null) 2 else 3); u32(b, counter.incrementAndGet().toLong())
            b.write(1); b.write(7); b.write("Command".toByteArray(Charsets.US_ASCII)); b.write(name.size); b.write(name)
            if (json != null) { val j = json.toString().toByteArray(Charsets.UTF_8); u32(b, j.size.toLong()); b.write(j) }
            send(b.toByteArray())
        }

        fun close() {
            closed = true
            try { input.close() } catch (e: Exception) { }
        }
    }
}
