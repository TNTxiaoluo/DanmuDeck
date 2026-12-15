using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DanmuDeck.Relay
{
    // The 「我的小电视」 cast target the phone 哔哩哔哩 app sees: SSDP on udp/1900, UPnP
    // description and SOAP on tcp/9956, and NVA control connections. Commands are not
    // played here; they are forwarded to the paired console (RelayHub.SendCommand) and
    // its status is reported back to the phone. Port of relay/android NvaReceiver.kt.
    // (9956, not 9958: 弹幕舱 for Windows on this PC may be using 9958 for its own receiver.)
    internal sealed class NvaReceiver
    {
        internal const int HttpPort = 9956;
        internal const string DeviceName = "我的小电视";
        private const string Nva = "urn:app-bilibili-com:service:NirvanaControl:3";
        private const string Server = "Linux/3.0.0, UPnP/1.0, Platinum/1.0.5.13";
        private static readonly IPAddress Group = IPAddress.Parse("239.255.255.250");

        private readonly string _uuid = Store.TvUuid;
        private readonly ConcurrentDictionary<Session, byte> _sessions = new ConcurrentDictionary<Session, byte>();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private UdpClient _ssdp;
        private TcpListener _http;
        private Timer _timer;
        private volatile bool _advertising;
        private volatile string _ip;
        private int _ticks, _lastState = -1;
        private volatile string _pendingUri, _pendingTitle;
        private volatile JsonObject _pendingContent;

        // The LAN address: the source address Windows would use for the default route
        // (VPN adapters such as Radmin's 26.x usually do not own it), else the first
        // private address of an up interface with a gateway.
        internal static string LocalIp()
        {
            try
            {
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                probe.Connect(new IPEndPoint(IPAddress.Parse("223.5.5.5"), 53)); // no packet is sent
                if (probe.LocalEndPoint is IPEndPoint local && IsPrivate(local.Address)) return local.Address.ToString();
            }
            catch (Exception) { }
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var p = n.GetIPProperties();
                    if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                    foreach (var a in p.UnicastAddresses)
                        if (a.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(a.Address)) return a.Address.ToString();
                }
            }
            catch (Exception) { }
            return null;
        }

        private static bool IsPrivate(IPAddress address)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
        }

        private static string Date() => DateTime.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture);

        private static string XmlValue(string xml, string name)
        {
            string local = Regex.Escape(name.Substring(name.IndexOf(':') + 1));
            var m = Regex.Match(xml ?? "", "<(?:\\w+:)?" + local + "(?:\\s[^>]*)?>(.*?)</(?:\\w+:)?" + local + ">", RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        private static string HtmlDecode(string s) => s.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&amp;", "&");

        private static string Clock(double seconds)
        {
            long t = double.IsNaN(seconds) || seconds < 0 ? 0 : (long)seconds;
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}", t / 3600, t / 60 % 60, t % 60);
        }

        internal void Start()
        {
            _ip = LocalIp();
            RelayHub.LocalIp = _ip;
            StartSsdp();
            StartHttp();
            _timer = new Timer(_ => Tick(), null, 1000, 1000);
        }

        internal void Stop()
        {
            if (_advertising) Notify("ssdp:byebye");
            _advertising = false;
            _stop.Cancel();
            _timer?.Dispose();
            try { _ssdp?.Dispose(); } catch (Exception) { }
            try { _http?.Stop(); } catch (Exception) { }
            foreach (var s in _sessions.Keys) s.Close();
            _sessions.Clear();
        }

        // Advertise only while a paired console is online, so the phone never lists a dead TV.
        internal void SetAdvertising(bool on)
        {
            if (_advertising == on) return;
            _advertising = on;
            RelayHub.Record(on ? "开始广播「" + DeviceName + "」" : "停止广播「" + DeviceName + "」");
            Notify(on ? "ssdp:alive" : "ssdp:byebye");
            if (!on) { foreach (var s in _sessions.Keys) s.Close(); _sessions.Clear(); }
        }

        // ------------------------------------------------------------------ SSDP

        private List<(string Type, string Usn)> Entries()
        {
            string d = "uuid:" + _uuid;
            var list = new List<(string, string)> { ("upnp:rootdevice", d + "::upnp:rootdevice"), (d, d) };
            foreach (var t in new[] { "urn:schemas-upnp-org:device:MediaRenderer:1", "urn:schemas-upnp-org:service:AVTransport:1",
                "urn:schemas-upnp-org:service:RenderingControl:1", "urn:schemas-upnp-org:service:ConnectionManager:1", Nva })
                list.Add((t, d + "::" + t));
            return list;
        }

        private string Location() => "http://" + _ip + ":" + HttpPort + "/description.xml";

        private void StartSsdp()
        {
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, 1900));
                if (_ip != null) udp.JoinMulticastGroup(Group, IPAddress.Parse(_ip)); else udp.JoinMulticastGroup(Group);
                if (_ip != null) udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, IPAddress.Parse(_ip).GetAddressBytes());
                udp.MulticastLoopback = true;
                _ssdp = udp;
                _ = SsdpLoop(udp);
            }
            catch (Exception ex)
            {
                RelayHub.Failure = "局域网发现（SSDP 1900）无法启动";
                RelayHub.Record("SSDP 失败：" + ex.Message);
            }
        }

        private async Task SsdpLoop(UdpClient udp)
        {
            while (!_stop.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                // net48 UdpClient.ReceiveAsync has no token overload; Stop() disposes
                // the socket, which makes this await throw and end the loop.
                try { packet = await udp.ReceiveAsync(); }
                catch (Exception) { if (_stop.IsCancellationRequested) return; continue; }
                if (!_advertising) continue;
                string text = Encoding.UTF8.GetString(packet.Buffer);
                if (!text.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase)) continue;
                var stMatch = Regex.Match(text, "^ST:\\s*(.+?)\\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!stMatch.Success) continue;
                string st = stMatch.Groups[1].Value;
                var all = Entries();
                var answers = all.Where(e => st == "ssdp:all" || e.Type == st).ToList();
                if (answers.Count == 0 && st.Contains("NirvanaControl")) answers.Add(all[all.Count - 1]);
                if (answers.Count == 0) continue;
                _ip = LocalIp() ?? _ip;
                try
                {
                    using var reply = new UdpClient(AddressFamily.InterNetwork);
                    foreach (var e in answers)
                    {
                        string msg = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nDATE: " + Date() + "\r\nEXT:\r\nLOCATION: " + Location() + "\r\nSERVER: " + Server + "\r\n" +
                            "ST: " + (st == "ssdp:all" ? e.Type : st) + "\r\nUSN: " + e.Usn + "\r\nBOOTID.UPNP.ORG: 1\r\nCONFIGID.UPNP.ORG: 1\r\n\r\n";
                        var bytes = Encoding.UTF8.GetBytes(msg);
                        await reply.SendAsync(bytes, bytes.Length, packet.RemoteEndPoint);
                    }
                }
                catch (Exception) { }
            }
        }

        private void Notify(string nts)
        {
            var udp = _ssdp;
            if (udp == null || _ip == null) return;
            try
            {
                foreach (var e in Entries())
                {
                    string msg = "NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: " + Location() + "\r\nNT: " + e.Type + "\r\nNTS: " + nts + "\r\n" +
                        "SERVER: " + Server + "\r\nUSN: " + e.Usn + "\r\nBOOTID.UPNP.ORG: 1\r\nCONFIGID.UPNP.ORG: 1\r\n\r\n";
                    var bytes = Encoding.UTF8.GetBytes(msg);
                    udp.Send(bytes, bytes.Length, new IPEndPoint(Group, 1900));
                }
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------ HTTP / NVA

        private void StartHttp()
        {
            try
            {
                _http = new TcpListener(IPAddress.Any, HttpPort);
                _http.Start();
                _ = AcceptLoop(_http);
            }
            catch (Exception ex)
            {
                RelayHub.Failure = "端口 " + HttpPort + " 无法监听";
                RelayHub.Record("HTTP 失败：" + ex.Message);
            }
        }

        private async Task AcceptLoop(TcpListener listener)
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(() => Connection(client));
            }
        }

        private static string ReadHead(Stream input)
        {
            var bytes = new List<byte>();
            while (bytes.Count < 16384)
            {
                int x = input.ReadByte();
                if (x < 0) return null;
                bytes.Add((byte)x);
                int n = bytes.Count;
                if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                    return Encoding.UTF8.GetString(bytes.ToArray(), 0, n - 4);
            }
            return null;
        }

        private void Connection(TcpClient client)
        {
            Session session = null;
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var input = new BufferedStream(stream);
                string head = ReadHead(input);
                if (head == null) return;
                var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                var first = lines[0].Split(' ');
                if (first.Length < 3) return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1)) { int k = line.IndexOf(':'); if (k > 0) headers[line.Substring(0, k).Trim()] = line.Substring(k + 1).Trim(); }
                string method = first[0].ToUpperInvariant(), path = first[1];
                if ((method == "SETUP" || method == "RESTORE" || method == "STARTRESTORE") && first[2].ToUpperInvariant().StartsWith("NVA/"))
                {
                    string id = headers.TryGetValue("Session", out var given) && !string.IsNullOrWhiteSpace(given) ? given : Guid.NewGuid().ToString("N");
                    Write(stream, "NVA/1.0 200 OK\r\nNvaVersion: 1\r\nSession: " + id + "\r\nConnection: Keep-Alive\r\nUUID: " + _uuid + "\r\nDate: " + Date() + "\r\n" +
                        "Content-Length: 0\r\nServer: " + Server + "\r\n\r\n");
                    string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";
                    session = new Session(this, input, stream, remote);
                    _sessions[session] = 0;
                    RelayHub.Record("手机已连接投屏（" + remote + "）");
                    if (method == "RESTORE") SendState(session);
                    session.Run();
                    return;
                }
                string body = "";
                if (headers.TryGetValue("Content-Length", out var lengthText) && int.TryParse(lengthText.Trim(), out int length))
                {
                    var b = new byte[Math.Min(Math.Max(length, 0), 1 << 20)];
                    int read = 0;
                    while (read < b.Length) { int k = input.Read(b, read, b.Length - read); if (k <= 0) break; read += k; }
                    body = Encoding.UTF8.GetString(b, 0, read);
                }
                HandleHttp(stream, method, path, headers, body);
            }
            catch (Exception) { }
            finally
            {
                if (session != null) { _sessions.TryRemove(session, out _); session.Close(); RelayHub.Record("手机投屏连接已断开"); }
                try { client.Dispose(); } catch (Exception) { }
            }
        }

        private static void Write(Stream output, string text, byte[] body = null)
        {
            lock (output)
            {
                var head = Encoding.UTF8.GetBytes(text);
                output.Write(head, 0, head.Length);
                if (body != null) output.Write(body, 0, body.Length);
                output.Flush();
            }
        }

        private void HandleHttp(Stream output, string method, string path, Dictionary<string, string> headers, string body)
        {
            string route = path.Split('?')[0];
            if (method == "SUBSCRIBE" || method == "UNSUBSCRIBE")
            {
                string sid = headers.TryGetValue("SID", out var given) ? given : "uuid:" + Guid.NewGuid();
                Write(output, "HTTP/1.1 200 OK\r\nSID: " + sid + "\r\nTIMEOUT: Second-1800\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            string xml = null;
            if (method == "GET" || method == "HEAD")
            {
                xml = route switch
                {
                    "/description.xml" => Description(),
                    "/dlna/NirvanaControl.xml" => Scpd("GetAppInfo|>PackageName>AppKey>Signature>CurrentSignedIn", "SetDanmakuSwitch|DesiredSwitch", "GetPlayInfo|Params>Content",
                        "GetAccountInfo|>VipInfo", "SwitchQuality|Qn", "Play", "Pause", "Stop", "Seek|Target", "SetSpeed|Speed"),
                    "/dlna/AVTransport.xml" => Scpd("SetAVTransportURI", "GetTransportInfo", "GetPositionInfo", "GetMediaInfo", "Play", "Pause", "Stop", "Seek"),
                    "/dlna/RenderingControl.xml" => Scpd("GetVolume", "SetVolume", "GetMute", "SetMute"),
                    "/dlna/ConnectionManager.xml" => Scpd("GetProtocolInfo", "GetCurrentConnectionIDs", "GetCurrentConnectionInfo"),
                    _ => null
                };
            }
            else if (method == "POST" && route.EndsWith("/action"))
            {
                xml = Soap(route, (headers.TryGetValue("SOAPACTION", out var a) ? a : "").Trim('"'), body);
            }
            if (xml == null) { Write(output, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); return; }
            var bytes = Encoding.UTF8.GetBytes(xml);
            Write(output, "HTTP/1.1 200 OK\r\nContent-Type: text/xml; charset=\"utf-8\"\r\nContent-Length: " + bytes.Length + "\r\nServer: " + Server + "\r\nEXT:\r\nConnection: close\r\n\r\n",
                method == "HEAD" ? null : bytes);
        }

        // The phone lists us as "云视听小电视-<brand>-<UUID tail>": name the console we forward to.
        private string Description()
        {
            string brand = RelayHub.Target()?.Platform == "windows" ? "Windows" : "Xbox";
            var s = new StringBuilder();
            foreach (var v in new[] { "AVTransport", "RenderingControl", "ConnectionManager" })
                s.Append("<service><serviceType>urn:schemas-upnp-org:service:" + v + ":1</serviceType><serviceId>urn:upnp-org:serviceId:" + v + "</serviceId><controlURL>/" + v + "/action</controlURL>" +
                    "<eventSubURL>/" + v + "/event</eventSubURL><SCPDURL>/dlna/" + v + ".xml</SCPDURL></service>");
            s.Append("<service><serviceType>" + Nva + "</serviceType><serviceId>urn:app-bilibili-com:serviceId:NirvanaControl</serviceId>" +
                "<controlURL>/NirvanaControl/action</controlURL><eventSubURL>/NirvanaControl/event</eventSubURL><SCPDURL>/dlna/NirvanaControl.xml</SCPDURL></service>");
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<root xmlns:dlna=\"urn:schemas-dlna-org:device-1-0\" xmlns=\"urn:schemas-upnp-org:device-1-0\">" +
                "<specVersion><major>1</major><minor>0</minor></specVersion><device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType><UDN>uuid:" + _uuid + "</UDN>" +
                "<friendlyName>" + DeviceName + "</friendlyName><manufacturer>Bilibili Inc.</manufacturer><manufacturerURL>https://bilibili.com/</manufacturerURL>" +
                "<modelDescription>云视听小电视</modelDescription><modelName>DanmuDeck Relay</modelName><modelNumber>1024</modelNumber><modelURL>https://app.bilibili.com/</modelURL>" +
                "<serialNumber>1024</serialNumber><X_brandName>" + brand + "</X_brandName><hostVersion>25</hostVersion><ottVersion>106400</ottVersion><channelName>master</channelName>" +
                "<capability>254</capability><dlna:X_DLNADOC>DMR-1.50</dlna:X_DLNADOC><dlna:X_DLNACAP>playcontainer-1-0</dlna:X_DLNACAP><serviceList>" + s + "</serviceList></device></root>";
        }

        private static string Scpd(params string[] actions)
        {
            var s = new StringBuilder();
            foreach (var spec in actions)
            {
                var p = spec.Split('|');
                var a = new StringBuilder();
                if (p.Length > 1)
                {
                    var halves = p[1].Split(new[] { '>' }, 2);
                    foreach (var n in halves[0].Split(',')) if (n.Length > 0) a.Append(Arg(n, "in"));
                    if (halves.Length > 1) foreach (var n in halves[1].Split('>')) if (n.Length > 0) a.Append(Arg(n, "out"));
                }
                s.Append("<action><name>" + p[0] + "</name><argumentList>" + a + "</argumentList></action>");
            }
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\"><specVersion><major>1</major><minor>0</minor></specVersion><actionList>" + s +
                "</actionList><serviceStateTable><stateVariable sendEvents=\"no\"><name>A_ARG_TYPE_String</name><dataType>string</dataType></stateVariable></serviceStateTable></scpd>";
        }

        private static string Arg(string n, string d) => "<argument><name>" + n + "</name><direction>" + d + "</direction><relatedStateVariable>A_ARG_TYPE_String</relatedStateVariable></argument>";

        private static JsonObject Status() => RelayHub.Status() ?? new JsonObject { ["state"] = 7 };

        private static int IntOf(JsonObject o, string key, int fallback) => int.TryParse(o[key]?.ToString(), out int v) ? v : fallback;
        private static double DoubleOf(JsonObject o, string key, double fallback)
            => double.TryParse(o[key]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;

        private string Soap(string route, string soapAction, string body)
        {
            string service = route.Trim('/').Split('/')[0];
            string type = service == "NirvanaControl" ? Nva : "urn:schemas-upnp-org:service:" + service + ":1";
            string action = soapAction.Substring(soapAction.LastIndexOf('#') + 1);
            if (action.Length == 0) action = Regex.Match(body, "<(?:\\w+:)?Body>\\s*<(?:\\w+:)?(\\w+)").Groups[1].Value;
            var st = Status();
            int state = IntOf(st, "state", 7);
            string r = "";
            switch (action)
            {
                case "SetAVTransportURI":
                {
                    string uri = HtmlDecode(XmlValue(body, "CurrentURI")), meta = HtmlDecode(XmlValue(body, "CurrentURIMetaData"));
                    _pendingUri = uri;
                    _pendingTitle = HtmlDecode(XmlValue(meta, "dc:title"));
                    _pendingContent = NvaExt.ContentFromUrl(uri) ?? NvaExt.Content(NvaExt.Decode(HtmlDecode(XmlValue(meta, "upnp:longDescription"))));
                    RelayHub.Record("DLNA 地址：" + (Uri.TryCreate(uri, UriKind.Absolute, out var u) ? u.Host : "-"));
                    string title = _pendingTitle;
                    _ = Task.Delay(1500).ContinueWith(_ => { if (_pendingUri == uri) StartPending(title); });
                    break;
                }
                case "Play": if (_pendingUri != null) StartPending(_pendingTitle); else Command("Resume", new JsonObject()); break;
                case "Pause": Command("Pause", new JsonObject()); break;
                case "Stop": Command("Stop", new JsonObject()); break;
                case "SetDanmakuSwitch":
                {
                    string d = XmlValue(body, "DesiredSwitch").ToLowerInvariant();
                    Command("SwitchDanmaku", new JsonObject { ["open"] = d == "1" || d == "true" || d == "on" || d == "open" });
                    break;
                }
                case "SetSpeed":
                    if (double.TryParse(XmlValue(body, "Speed"), NumberStyles.Float, CultureInfo.InvariantCulture, out double speed) && speed > 0)
                        Command("SwitchSpeed", new JsonObject { ["speed"] = speed });
                    break;
                case "Seek":
                {
                    string t = XmlValue(body, "Target");
                    double? seconds = double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain) ? plain : null;
                    var parts = t.Split(':');
                    if (seconds == null && parts.Length == 3)
                        seconds = parts.Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ? x : 0).Aggregate(0.0, (acc, x) => acc * 60 + x);
                    if (seconds != null) Command("Seek", new JsonObject { ["seekTs"] = Math.Max(0L, (long)seconds.Value) });
                    break;
                }
                case "GetAccountInfo": r = "<VipInfo>0</VipInfo>"; break;
                case "GetPlayInfo": r = "<Content></Content>"; break;
                case "GetTransportInfo":
                    r = "<CurrentTransportState>" + (state == 4 ? "PLAYING" : state == 5 ? "PAUSED_PLAYBACK" : state == 3 ? "TRANSITIONING" : "STOPPED") +
                        "</CurrentTransportState><CurrentTransportStatus>OK</CurrentTransportStatus><CurrentSpeed>1</CurrentSpeed>";
                    break;
                case "GetPositionInfo":
                    r = "<Track>1</Track><TrackDuration>" + Clock(DoubleOf(st, "duration", 0)) + "</TrackDuration><TrackMetaData></TrackMetaData><TrackURI></TrackURI>" +
                        "<RelTime>" + Clock(DoubleOf(st, "position", 0)) + "</RelTime><AbsTime>" + Clock(DoubleOf(st, "position", 0)) + "</AbsTime><RelCount>2147483647</RelCount><AbsCount>2147483647</AbsCount>";
                    break;
                case "GetMediaInfo":
                    r = "<NrTracks>1</NrTracks><MediaDuration>" + Clock(DoubleOf(st, "duration", 0)) + "</MediaDuration><CurrentURI></CurrentURI><CurrentURIMetaData></CurrentURIMetaData>" +
                        "<NextURI></NextURI><NextURIMetaData></NextURIMetaData><PlayMedium>NETWORK</PlayMedium><RecordMedium>NOT_IMPLEMENTED</RecordMedium><WriteStatus>NOT_IMPLEMENTED</WriteStatus>";
                    break;
                case "GetVolume": r = "<CurrentVolume>" + IntOf(st, "volume", 50) + "</CurrentVolume>"; break;
                case "GetMute": r = "<CurrentMute>0</CurrentMute>"; break;
                case "GetProtocolInfo": r = "<Source></Source><Sink>http-get:*:*:*</Sink>"; break;
                case "GetCurrentConnectionIDs": r = "<ConnectionIDs>0</ConnectionIDs>"; break;
                case "GetAppInfo": r = "<PackageName>com.xiaodianshi.tv.yst</PackageName><AppKey></AppKey><Signature></Signature><CurrentSignedIn>0</CurrentSignedIn>"; break;
            }
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body><u:" + action + "Response xmlns:u=\"" + type + "\">" + r + "</u:" + action + "Response></s:Body></s:Envelope>";
        }

        private void StartPending(string title)
        {
            string uri = _pendingUri;
            var content = _pendingContent;
            _pendingUri = null;
            _pendingContent = null;
            if (string.IsNullOrWhiteSpace(uri)) return;
            if (content != null)
            {
                if (content["title"] == null && !string.IsNullOrWhiteSpace(title)) content["title"] = title;
                Command("Play", content);
            }
            else Command("PlayDirectUrl", new JsonObject { ["url"] = uri, ["title"] = title ?? "" });
        }

        private static Task<JsonObject> Command(string action, JsonObject parameters) => RelayHub.SendCommand(action, parameters);

        // ------------------------------------------------------------- NVA session

        private void OnNvaCommand(Session session, string method, uint counter, JsonObject parameters)
        {
            RelayHub.Record("NVA " + method);
            if (method == "GetVolume") { session.Result(counter, new JsonObject { ["volume"] = IntOf(Status(), "volume", 50) }); return; }
            // Acknowledge first: the phone waits for the reply before it shows the remote screen.
            session.Result(counter, null);
            switch (method)
            {
                case "Play":
                    _lastState = -1;
                    ResetExtras();
                    Broadcast("OnPlayState", new JsonObject { ["playState"] = 3 });
                    Command("Play", parameters);
                    break;
                case "PlayUrl":
                {
                    string url = (string)parameters["url"] ?? "";
                    var content = NvaExt.ContentFromUrl(url);
                    if (content != null) { _lastState = -1; Command("Play", content); }
                    else if (url.Length > 0) Command("PlayDirectUrl", new JsonObject { ["url"] = url, ["title"] = (string)parameters["title"] ?? "" });
                    break;
                }
                case "SwitchQn": Command("SwitchQn", parameters); ResetExtras(); break;
                case "Pause": case "Resume": case "Stop": case "Seek": case "SetVolume": Command(method, parameters); break;
                case "SwitchDanmaku":
                    Command(method, parameters);
                    bool open = true;
                    try { open = parameters["open"]?.GetValue<bool>() ?? true; } catch (Exception) { }
                    Broadcast("OnDanmakuSwitch", new JsonObject { ["open"] = open });
                    break;
                case "SwitchSpeed":
                    Command(method, parameters).ContinueWith(t => { if (t.Result != null) Broadcast("SpeedChanged", Compat.Clone(t.Result).AsObject()); });
                    break;
            }
        }

        private void Broadcast(string action, JsonObject content)
        {
            foreach (var s in _sessions.Keys) s.Command(action, content);
        }

        private void SendState(Session s)
        {
            var st = Status();
            int state = IntOf(st, "state", 7);
            if (state <= 0) return;
            s.Command("OnPlayState", new JsonObject { ["playState"] = state });
            double duration = DoubleOf(st, "duration", 0);
            if (duration > 0) s.Command("OnProgress", new JsonObject { ["duration"] = (long)duration, ["position"] = (long)DoubleOf(st, "position", 0) });
        }

        private void Tick()
        {
            try
            {
                if (_stop.IsCancellationRequested) return;
                if (_advertising && ++_ticks % 10 == 0) Notify("ssdp:alive");
                if (_sessions.IsEmpty) return;
                foreach (var s in _sessions.Keys) s.Ping();
                var st = Status();
                int state = IntOf(st, "state", 7);
                if (state > 0 && state != _lastState)
                {
                    _lastState = state;
                    Broadcast("OnPlayState", new JsonObject { ["playState"] = state });
                }
                if (state == 4 || state == 5)
                {
                    Broadcast("OnProgress", new JsonObject { ["duration"] = Math.Max(0L, (long)DoubleOf(st, "duration", 0)), ["position"] = Math.Max(0L, (long)DoubleOf(st, "position", 0)) });
                    BroadcastExtras(st);
                }
            }
            catch (Exception) { }
        }

        private string _sentQuality, _sentEpisode;
        private double? _sentSpeed;
        private bool? _sentDanmaku;

        private void ResetExtras() { _sentQuality = null; _sentEpisode = null; _sentSpeed = null; _sentDanmaku = null; }

        // Kept in sync whenever they change on either side, so the phone's controls stay enabled.
        private void BroadcastExtras(JsonObject st)
        {
            if (st["episode"] is JsonObject e) { string t = e.ToJsonString(); if (t != _sentEpisode) { _sentEpisode = t; Broadcast("OnEpisodeSwitch", Compat.Clone(e).AsObject()); } }
            if (st["quality"] is JsonObject q) { string t = q.ToJsonString(); if (t != _sentQuality) { _sentQuality = t; Broadcast("OnQnSwitch", Compat.Clone(q).AsObject()); } }
            if (st["speed"] != null)
            {
                double speed = DoubleOf(st, "speed", 1);
                if (speed != _sentSpeed)
                {
                    _sentSpeed = speed;
                    Broadcast("SpeedChanged", new JsonObject { ["currSpeed"] = speed, ["supportSpeedList"] = new JsonArray(0.5, 0.75, 1.0, 1.25, 1.5, 2.0) });
                }
            }
            if (st["danmaku"] != null)
            {
                bool open = true;
                try { open = st["danmaku"].GetValue<bool>(); } catch (Exception) { }
                if (open != _sentDanmaku) { _sentDanmaku = open; Broadcast("OnDanmakuSwitch", new JsonObject { ["open"] = open }); }
            }
        }

        // NVA frames (big-endian):
        //   command  E0 nn <counter u32> 01 07 "Command" <len u8> <method> [<len u32> <json>]   nn = 2 or 3
        //   reply    C0 00 <counter u32>   |   C0 01 <counter u32> <len u32> <json>
        //   ping     E4 00 <counter u32>
        private sealed class Session
        {
            private readonly NvaReceiver _owner;
            private readonly Stream _input, _output;
            private int _counter;
            private volatile bool _closed;
            internal readonly string Remote;

            internal Session(NvaReceiver owner, Stream input, Stream output, string remote) { _owner = owner; _input = input; _output = output; Remote = remote; }

            private void ReadFully(byte[] buffer)
            {
                int read = 0;
                while (read < buffer.Length) { int n = _input.Read(buffer, read, buffer.Length - read); if (n <= 0) throw new EndOfStreamException(); read += n; }
            }

            private byte U8() { int b = _input.ReadByte(); if (b < 0) throw new EndOfStreamException(); return (byte)b; }
            private uint U32() { var b = new byte[4]; ReadFully(b); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }

            internal void Run()
            {
                while (!_closed)
                {
                    int kind = U8(), count = U8();
                    uint ctr = U32();
                    if (kind == 0xE4) continue;
                    if (kind == 0xC0) { if (count == 1) ReadFully(new byte[U32()]); continue; }
                    if (kind != 0xE0) return;
                    U8();
                    ReadFully(new byte[U8()]);
                    var mb = new byte[U8()];
                    ReadFully(mb);
                    string method = Encoding.UTF8.GetString(mb);
                    var parameters = new JsonObject();
                    if (count == 3)
                    {
                        uint n = U32();
                        if (n > 1 << 20) return;
                        var jb = new byte[n];
                        ReadFully(jb);
                        try { parameters = JsonNode.Parse(jb) as JsonObject ?? new JsonObject(); } catch (Exception) { }
                    }
                    _owner.OnNvaCommand(this, method, ctr, parameters);
                }
            }

            private static void U32(List<byte> b, uint v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }

            private void Send(List<byte> bytes)
            {
                if (_closed) return;
                try { lock (_output) { var payload = bytes.ToArray(); _output.Write(payload, 0, payload.Length); _output.Flush(); } } catch (Exception) { _closed = true; }
            }

            internal void Result(uint ctr, JsonObject json)
            {
                var b = new List<byte> { 0xC0, (byte)(json == null ? 0 : 1) };
                U32(b, ctr);
                if (json != null) { var j = Encoding.UTF8.GetBytes(json.ToJsonString()); U32(b, (uint)j.Length); b.AddRange(j); }
                Send(b);
            }

            internal void Ping()
            {
                var b = new List<byte> { 0xE4, 0 };
                U32(b, (uint)Interlocked.Increment(ref _counter));
                Send(b);
            }

            internal void Command(string action, JsonObject json)
            {
                var name = Encoding.ASCII.GetBytes(action);
                var b = new List<byte> { 0xE0, (byte)(json == null ? 2 : 3) };
                U32(b, (uint)Interlocked.Increment(ref _counter));
                b.Add(1); b.Add(7); b.AddRange(Encoding.ASCII.GetBytes("Command")); b.Add((byte)name.Length); b.AddRange(name);
                if (json != null) { var j = Encoding.UTF8.GetBytes(json.ToJsonString()); U32(b, (uint)j.Length); b.AddRange(j); }
                Send(b);
            }

            internal void Close()
            {
                _closed = true;
                try { _output.Dispose(); } catch (Exception) { }
            }
        }
    }
}
