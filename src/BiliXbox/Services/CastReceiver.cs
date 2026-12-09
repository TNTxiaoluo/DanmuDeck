using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;
using Windows.Storage;
using Windows.Storage.Streams;

namespace BiliXbox.Services
{
    // Cast target for the phone 哔哩哔哩 app ("投屏"). The phone finds TVs by
    // SSDP (udp/1900) as UPnP MediaRenderers that also offer Bilibili's
    // NirvanaControl service, reads the device description over HTTP, then
    // opens a "SETUP /projection NVA/1.0" connection on tcp/9958 and sends
    // Play {aid, cid, epId, roomId, seekTs...}, Pause, Resume, Seek, Stop...
    // as binary NVA frames. The video is then played by this app's own player
    // with danmaku. Plain DLNA senders (SetAVTransportURI) are answered too:
    // a Bilibili URL with its nva_ext payload plays the same way, and any
    // other http(s) media URL is handed to the page as a direct URL.
    //
    // Protocol notes: public write-ups of the NVA protocol
    // (xfangfang.github.io/028) and the MIT-licensed receivers
    // Macast-plugins/nirvana and autulin/kodi-bilibili-cast.
    internal sealed class CastReceiver : IDisposable
    {
        internal const string HttpPort = "9958";
        private const string SsdpAddress = "239.255.255.250";
        private const string SsdpPort = "1900";
        private const string ServerHeader = "Linux/3.0.0, UPnP/1.0, Platinum/1.0.5.13";
        private const string NvaService = "urn:app-bilibili-com:service:NirvanaControl:3";
        private const string EnabledKey = "castReceiverEnabled";
        private const string UuidKey = "castReceiverNvaUuid";

        internal static bool Enabled
        {
            get
            {
                try { return !(ApplicationData.Current.LocalSettings.Values[EnabledKey] is bool value) || value; }
                catch (Exception) { return true; }
            }
            set { try { ApplicationData.Current.LocalSettings.Values[EnabledKey] = value; } catch (Exception) { } }
        }

        // The phone app only offers 官方投屏 (NVA: danmaku, speed, 1080P) to a renderer
        // named exactly "我的小电视" with a TV-style UDN ("XY" + 35 [0-9A-Z]);
        // anything else is downgraded to plain 720P DLNA.
        private const string PhoneAccountKey = "castPhoneAccountPlayback";

        // Opt-in: casts play with the phone account's access grant (off by default).
        internal static bool PhoneAccountPlayback
        {
            get
            {
                try { return ApplicationData.Current.LocalSettings.Values[PhoneAccountKey] is bool value && value; }
                catch (Exception) { return false; }
            }
            set { try { ApplicationData.Current.LocalSettings.Values[PhoneAccountKey] = value; } catch (Exception) { } }
        }

        internal static string DeviceName => "我的小电视";

        private static string Uuid
        {
            get
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                string uuid = values[UuidKey] as string;
                if (string.IsNullOrWhiteSpace(uuid)) values[UuidKey] = uuid = NewTvUuid();
                return uuid;
            }
        }

        private static string NewTvUuid()
        {
            const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            var bytes = new byte[35];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var text = new StringBuilder("XY", 37);
            foreach (byte value in bytes) text.Append(alphabet[value % alphabet.Length]);
            return text.ToString();
        }

        private readonly Func<CastCommand, Task<JObject>> _command;
        private readonly Func<CastStatus> _status;
        private readonly object _sync = new object();
        private readonly List<NvaSession> _sessions = new List<NvaSession>();
        private readonly string _uuid;
        private StreamSocketListener _listener;
        private DatagramSocket _ssdp;
        private Timer _timer;
        private int _ticks;
        private int _lastState = -1;
        private bool _disposed;
        // Plain DLNA: the URI set by SetAVTransportURI waits for Play.
        private string _pendingUri, _pendingTitle;
        private JObject _pendingContent;

        internal CastReceiver(Func<CastCommand, Task<JObject>> command, Func<CastStatus> status)
        {
            _command = command ?? throw new ArgumentNullException(nameof(command));
            _status = status ?? throw new ArgumentNullException(nameof(status));
            _uuid = Uuid;
        }

        internal bool Running => _listener != null;
        internal string Failure { get; private set; } = "";
        internal string Address { get; private set; } = "";

        internal async Task StartAsync()
        {
            if (_listener != null) return;
            var listener = new StreamSocketListener();
            listener.Control.KeepAlive = true;
            listener.ConnectionReceived += OnConnection;
            try { await listener.BindServiceNameAsync(HttpPort); }
            catch (Exception ex)
            {
                listener.Dispose();
                Failure = "端口 " + HttpPort + " 无法监听（" + ex.HResult.ToString("X8") + "）";
                PlaybackDiagnosticsLog.Record("cast-start-failed stage=tcp hresult=" + ex.HResult.ToString("X8"));
                throw;
            }
            _listener = listener;
            Address = LanAddress() ?? "";
            try
            {
                var ssdp = new DatagramSocket();
                // Share udp/1900 with any other SSDP listener on the console.
                ssdp.Control.MulticastOnly = true;
                ssdp.MessageReceived += OnSsdpMessage;
                await ssdp.BindServiceNameAsync(SsdpPort);
                ssdp.JoinMulticastGroup(new HostName(SsdpAddress));
                _ssdp = ssdp;
            }
            catch (Exception ex)
            {
                Failure = "局域网发现（SSDP）无法启动（" + ex.HResult.ToString("X8") + "）";
                PlaybackDiagnosticsLog.Record("cast-start-failed stage=ssdp hresult=" + ex.HResult.ToString("X8"));
            }
            PlaybackDiagnosticsLog.Record("cast-listening tcp=" + HttpPort + " ssdp=" + (_ssdp != null) + " ip=" + Address);
            _timer = new Timer(OnTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            await NotifyAsync("ssdp:alive");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var timer = _timer; _timer = null;
            try { timer?.Dispose(); } catch (Exception) { }
            var ssdp = _ssdp;
            if (ssdp != null)
            {
                try { NotifyAsync("ssdp:byebye").Wait(500); } catch (Exception) { }
                _ssdp = null;
                try { ssdp.Dispose(); } catch (Exception) { }
            }
            var listener = _listener; _listener = null;
            try { listener?.Dispose(); } catch (Exception) { }
            List<NvaSession> sessions;
            lock (_sync) { sessions = _sessions.ToList(); _sessions.Clear(); }
            foreach (var session in sessions) session.Close();
        }

        // ---------------------------------------------------------------- SSDP

        private IEnumerable<KeyValuePair<string, string>> Entries()
        {
            string device = "uuid:" + _uuid;
            yield return new KeyValuePair<string, string>("upnp:rootdevice", device + "::upnp:rootdevice");
            yield return new KeyValuePair<string, string>(device, device);
            foreach (string type in new[]
            {
                "urn:schemas-upnp-org:device:MediaRenderer:1", "urn:schemas-upnp-org:service:AVTransport:1",
                "urn:schemas-upnp-org:service:RenderingControl:1", "urn:schemas-upnp-org:service:ConnectionManager:1", NvaService
            })
                yield return new KeyValuePair<string, string>(type, device + "::" + type);
        }

        private string Location(string address) => "http://" + address + ":" + HttpPort + "/description.xml";

        private async void OnSsdpMessage(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                string text;
                using (var reader = args.GetDataReader())
                {
                    reader.UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8;
                    text = reader.ReadString(reader.UnconsumedBufferLength);
                }
                if (!text.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase)) return;
                var match = Regex.Match(text, @"^ST:\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!match.Success) return;
                string st = match.Groups[1].Value;
                var entries = Entries().ToList();
                var answers = st == "ssdp:all" ? entries : entries.Where(entry => entry.Key == st).ToList();
                if (answers.Count == 0 && st.IndexOf("NirvanaControl", StringComparison.OrdinalIgnoreCase) >= 0)
                    answers.Add(entries.Last());
                if (answers.Count == 0) return;
                string address = LanAddress() ?? Address;
                if (string.IsNullOrEmpty(address)) return;
                if (_ssdp == null) return;
                // The multicast listener cannot send unicast replies
                // (E_ILLEGAL_METHOD_CALL); answer from a separate socket.
                using (var reply = new DatagramSocket())
                {
                    await reply.ConnectAsync(args.RemoteAddress, args.RemotePort);
                    var writer = new DataWriter(reply.OutputStream);
                    foreach (var answer in answers)
                    {
                        writer.WriteString("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nDATE: " + HttpDate() + "\r\nEXT:\r\nLOCATION: "
                            + Location(address) + "\r\nSERVER: " + ServerHeader + "\r\nST: " + (st == "ssdp:all" ? answer.Key : st)
                            + "\r\nUSN: " + answer.Value + "\r\nBOOTID.UPNP.ORG: 1\r\nCONFIGID.UPNP.ORG: 1\r\n\r\n");
                        await writer.StoreAsync();
                    }
                    writer.DetachStream();
                }
                PlaybackDiagnosticsLog.Record("cast-ssdp-reply st=" + st + " to=" + args.RemoteAddress.CanonicalName);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { PlaybackDiagnosticsLog.Record("cast-ssdp-reply-failed hresult=" + ex.HResult.ToString("X8")); }
        }

        private async Task NotifyAsync(string nts)
        {
            var socket = _ssdp;
            string address = LanAddress() ?? Address;
            if (socket == null || string.IsNullOrEmpty(address)) return;
            try
            {
                using (var output = await socket.GetOutputStreamAsync(new HostName(SsdpAddress), SsdpPort))
                using (var writer = new DataWriter(output))
                {
                    foreach (var entry in Entries())
                    {
                        writer.WriteString("NOTIFY * HTTP/1.1\r\nHOST: " + SsdpAddress + ":" + SsdpPort + "\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: "
                            + Location(address) + "\r\nNT: " + entry.Key + "\r\nNTS: " + nts + "\r\nSERVER: " + ServerHeader + "\r\nUSN: " + entry.Value
                            + "\r\nBOOTID.UPNP.ORG: 1\r\nCONFIGID.UPNP.ORG: 1\r\n\r\n");
                        await writer.StoreAsync();
                    }
                    writer.DetachStream();
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { PlaybackDiagnosticsLog.Record("cast-ssdp-notify-failed hresult=" + ex.HResult.ToString("X8")); }
        }

        // ------------------------------------------------------------ HTTP/NVA

        private async void OnConnection(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            var socket = args.Socket;
            NvaSession session = null;
            try
            {
                var input = socket.InputStream.AsStreamForRead(0);
                var output = socket.OutputStream.AsStreamForWrite(0);
                var head = await ReadHeadAsync(input);
                if (head == null) return;
                var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                var first = lines[0].Split(' ');
                if (first.Length < 3) return;
                string method = first[0].ToUpperInvariant(), path = first[1], protocol = first[2].ToUpperInvariant();
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }
                if ((method == "SETUP" || method == "RESTORE" || method == "STARTRESTORE") && protocol.StartsWith("NVA/", StringComparison.Ordinal))
                {
                    string id;
                    if (!headers.TryGetValue("Session", out id) || string.IsNullOrWhiteSpace(id)) id = Guid.NewGuid().ToString("N");
                    await WriteAsync(output, "NVA/1.0 200 OK\r\nNvaVersion: 1\r\nSession: " + id + "\r\nConnection: Keep-Alive\r\nUUID: " + _uuid
                        + "\r\nDate: " + HttpDate() + "\r\nContent-Length: 0\r\nServer: " + ServerHeader + "\r\n\r\n");
                    session = new NvaSession(this, input, output, socket.Information.RemoteAddress?.CanonicalName ?? "");
                    lock (_sync) _sessions.Add(session);
                    PlaybackDiagnosticsLog.Record("cast-nva-connected method=" + method + " from=" + session.Remote);
                    if (method == "RESTORE") SendState(session, true);
                    await session.RunAsync();
                    return;
                }
                string body = "";
                string lengthText;
                int length;
                if (headers.TryGetValue("Content-Length", out lengthText) && int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out length)
                    && length > 0 && length <= 1 << 20)
                {
                    var buffer = new byte[length];
                    int read = 0;
                    while (read < length)
                    {
                        int count = await input.ReadAsync(buffer, read, length - read);
                        if (count <= 0) break;
                        read += count;
                    }
                    body = Encoding.UTF8.GetString(buffer, 0, read);
                }
                string agent, soap;
                headers.TryGetValue("User-Agent", out agent); headers.TryGetValue("SOAPACTION", out soap);
                PlaybackDiagnosticsLog.Record("cast-http " + method + " " + path.Split('?')[0] + (string.IsNullOrEmpty(soap) ? "" : " action=" + soap.Trim('"'))
                    + " ua=" + (agent ?? "-"));
                await HandleHttpAsync(output, method, path, headers, body);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { PlaybackDiagnosticsLog.Record("cast-connection-closed error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8")); }
            finally
            {
                if (session != null)
                {
                    lock (_sync) _sessions.Remove(session);
                    session.Close();
                    PlaybackDiagnosticsLog.Record("cast-nva-disconnected from=" + session.Remote);
                }
                try { socket.Dispose(); } catch (Exception) { }
            }
        }

        private static async Task<string> ReadHeadAsync(Stream input)
        {
            var bytes = new List<byte>(512);
            var one = new byte[1];
            while (bytes.Count < 16384)
            {
                int read = await input.ReadAsync(one, 0, 1);
                if (read <= 0) return null;
                bytes.Add(one[0]);
                int n = bytes.Count;
                if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                    return Encoding.UTF8.GetString(bytes.ToArray(), 0, n - 4);
            }
            return null;
        }

        private static async Task WriteAsync(Stream output, string text, byte[] body = null)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await output.WriteAsync(bytes, 0, bytes.Length);
            if (body != null) await output.WriteAsync(body, 0, body.Length);
            await output.FlushAsync();
        }

        private async Task HandleHttpAsync(Stream output, string method, string path, Dictionary<string, string> headers, string body)
        {
            string route = path.Split('?')[0];
            if (method == "SUBSCRIBE" || method == "UNSUBSCRIBE")
            {
                string sid;
                if (!headers.TryGetValue("SID", out sid)) sid = "uuid:" + Guid.NewGuid().ToString("D");
                await WriteAsync(output, "HTTP/1.1 200 OK\r\nSID: " + sid + "\r\nTIMEOUT: Second-1800\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            string xml = null;
            if (method == "GET" || method == "HEAD")
            {
                if (route == "/description.xml") xml = DescriptionXml();
                else if (route == "/dlna/NirvanaControl.xml")
                    xml = Scpd(new[] { "GetAppInfo|>PackageName>AppKey>Signature>CurrentSignedIn", "SetDanmakuSwitch|DesiredSwitch", "GetPlayInfo|Params>Content",
                        "GetAccountInfo|>VipInfo", "SwitchQuality|Qn", "Play", "Pause", "Stop", "Seek|Target", "SetSpeed|Speed" });
                else if (route == "/dlna/AVTransport.xml")
                    xml = Scpd(new[] { "SetAVTransportURI", "GetTransportInfo", "GetPositionInfo", "GetMediaInfo", "Play", "Pause", "Stop", "Seek" });
                else if (route == "/dlna/RenderingControl.xml") xml = Scpd(new[] { "GetVolume", "SetVolume", "GetMute", "SetMute" });
                else if (route == "/dlna/ConnectionManager.xml") xml = Scpd(new[] { "GetProtocolInfo", "GetCurrentConnectionIDs", "GetCurrentConnectionInfo" });
            }
            else if (method == "POST" && route.EndsWith("/action", StringComparison.Ordinal))
            {
                string soapAction;
                headers.TryGetValue("SOAPACTION", out soapAction);
                xml = await SoapAsync(route, (soapAction ?? "").Trim('"'), body);
            }
            if (xml == null)
            {
                await WriteAsync(output, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(xml);
            await WriteAsync(output, "HTTP/1.1 200 OK\r\nContent-Type: text/xml; charset=\"utf-8\"\r\nContent-Length: " + bytes.Length.ToString(CultureInfo.InvariantCulture)
                + "\r\nServer: " + ServerHeader + "\r\nEXT:\r\nConnection: close\r\n\r\n", method == "HEAD" ? null : bytes);
        }

        private string DescriptionXml()
        {
            var services = new StringBuilder();
            foreach (var service in new[] { "AVTransport", "RenderingControl", "ConnectionManager" })
                services.Append("<service><serviceType>urn:schemas-upnp-org:service:" + service + ":1</serviceType><serviceId>urn:upnp-org:serviceId:" + service
                    + "</serviceId><controlURL>/" + service + "/action</controlURL><eventSubURL>/" + service + "/event</eventSubURL><SCPDURL>/dlna/" + service + ".xml</SCPDURL></service>");
            services.Append("<service><serviceType>" + NvaService + "</serviceType><serviceId>urn:app-bilibili-com:serviceId:NirvanaControl</serviceId>"
                + "<controlURL>/NirvanaControl/action</controlURL><eventSubURL>/NirvanaControl/event</eventSubURL><SCPDURL>/dlna/NirvanaControl.xml</SCPDURL></service>");
            // The phone app lists a renderer as a Bilibili TV from these fields.
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<root xmlns:dlna=\"urn:schemas-dlna-org:device-1-0\" xmlns=\"urn:schemas-upnp-org:device-1-0\">"
                + "<specVersion><major>1</major><minor>0</minor></specVersion><device>"
                + "<deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType><UDN>uuid:" + _uuid + "</UDN>"
                + "<friendlyName>" + WebUtility.HtmlEncode(DeviceName) + "</friendlyName><manufacturer>Bilibili Inc.</manufacturer>"
                + "<manufacturerURL>https://bilibili.com/</manufacturerURL><modelDescription>云视听小电视</modelDescription><modelName>DanmuDeck Xbox</modelName>"
                + "<modelNumber>1024</modelNumber><modelURL>https://app.bilibili.com/</modelURL><serialNumber>1024</serialNumber>"
                + "<X_brandName>Xbox</X_brandName><hostVersion>25</hostVersion><ottVersion>106400</ottVersion><channelName>master</channelName><capability>254</capability>"
                + "<dlna:X_DLNADOC>DMR-1.50</dlna:X_DLNADOC><dlna:X_DLNACAP>playcontainer-1-0</dlna:X_DLNACAP>"
                + "<serviceList>" + services + "</serviceList></device></root>";
        }

        private static string Scpd(IEnumerable<string> actions)
            => "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\"><specVersion><major>1</major><minor>0</minor></specVersion><actionList>"
               + string.Concat(actions.Select(ScpdAction))
               + "</actionList><serviceStateTable><stateVariable sendEvents=\"no\"><name>A_ARG_TYPE_String</name><dataType>string</dataType></stateVariable></serviceStateTable></scpd>";

        // "Name|in1,in2>out1>out2": NirvanaControl's argument lists are what mark a Bilibili receiver.
        private static string ScpdAction(string spec)
        {
            var parts = spec.Split('|');
            var args = new StringBuilder();
            if (parts.Length > 1)
            {
                var halves = parts[1].Split(new[] { '>' }, 2);
                foreach (var name in halves[0].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) args.Append(ScpdArgument(name, "in"));
                if (halves.Length > 1)
                    foreach (var name in halves[1].Split(new[] { '>' }, StringSplitOptions.RemoveEmptyEntries)) args.Append(ScpdArgument(name, "out"));
            }
            return "<action><name>" + parts[0] + "</name><argumentList>" + args + "</argumentList></action>";
        }

        private static string ScpdArgument(string name, string direction)
            => "<argument><name>" + name + "</name><direction>" + direction + "</direction><relatedStateVariable>A_ARG_TYPE_String</relatedStateVariable></argument>";

        private async Task<string> SoapAsync(string route, string soapAction, string body)
        {
            string service = route.Trim('/').Split('/')[0];
            string serviceType = service == "NirvanaControl" ? NvaService : "urn:schemas-upnp-org:service:" + service + ":1";
            int hash = soapAction.LastIndexOf('#');
            string action = hash >= 0 ? soapAction.Substring(hash + 1) : soapAction;
            if (string.IsNullOrEmpty(action))
            {
                var match = Regex.Match(body ?? "", @"<(?:\w+:)?Body>\s*<(?:\w+:)?(\w+)");
                if (match.Success) action = match.Groups[1].Value;
            }
            string result = "";
            var status = SafeStatus();
            switch (action)
            {
                case "SetAVTransportURI":
                    _pendingUri = WebUtility.HtmlDecode(XmlValue(body, "CurrentURI"));
                    string meta = WebUtility.HtmlDecode(XmlValue(body, "CurrentURIMetaData"));
                    _pendingTitle = WebUtility.HtmlDecode(XmlValue(meta, "dc:title"));
                    _pendingContent = NvaExtContent(_pendingUri) ?? NvaContent(NvaExt.Decode(WebUtility.HtmlDecode(XmlValue(meta, "upnp:longDescription"))));
                    PlaybackDiagnosticsLog.Record("cast-dlna-uri host=" + SafeHost(_pendingUri) + " identity=" + DescribeContent(_pendingContent));
                    // Most senders follow with Play; some never do.
                    var uri = _pendingUri; var title = _pendingTitle;
                    var ignored = Task.Delay(1500).ContinueWith(_ => { if (_pendingUri == uri) StartPendingUri(title); });
                    break;
                case "Play":
                    if (_pendingUri != null) StartPendingUri(_pendingTitle);
                    else await RunCommandAsync("Resume", new JObject());
                    break;
                case "Pause": await RunCommandAsync("Pause", new JObject()); break;
                case "SetDanmakuSwitch":
                    string desired = XmlValue(body, "DesiredSwitch").ToLowerInvariant();
                    await RunCommandAsync("SwitchDanmaku", new JObject { ["open"] = desired == "1" || desired == "true" || desired == "on" || desired == "open" });
                    break;
                case "SetSpeed":
                    double rate;
                    if (double.TryParse(XmlValue(body, "Speed"), NumberStyles.Float, CultureInfo.InvariantCulture, out rate) && rate > 0)
                        await RunCommandAsync("SwitchSpeed", new JObject { ["speed"] = rate });
                    break;
                case "GetAccountInfo": result = "<VipInfo>0</VipInfo>"; break;
                case "GetPlayInfo": result = "<Content></Content>"; break;
                case "Stop": await RunCommandAsync("Stop", new JObject()); break;
                case "Seek":
                    TimeSpan target;
                    double targetSeconds;
                    string targetText = XmlValue(body, "Target");
                    if (double.TryParse(targetText, NumberStyles.Float, CultureInfo.InvariantCulture, out targetSeconds))
                        await RunCommandAsync("Seek", new JObject { ["seekTs"] = (long)Math.Max(0, targetSeconds) });
                    else if (TimeSpan.TryParse(targetText, CultureInfo.InvariantCulture, out target))
                        await RunCommandAsync("Seek", new JObject { ["seekTs"] = (long)target.TotalSeconds });
                    break;
                case "GetTransportInfo":
                    result = "<CurrentTransportState>" + (status.State == 4 ? "PLAYING" : status.State == 5 ? "PAUSED_PLAYBACK" : status.State == 3 ? "TRANSITIONING" : "STOPPED")
                        + "</CurrentTransportState><CurrentTransportStatus>OK</CurrentTransportStatus><CurrentSpeed>1</CurrentSpeed>";
                    break;
                case "GetPositionInfo":
                    result = "<Track>1</Track><TrackDuration>" + Clock(status.Duration) + "</TrackDuration><TrackMetaData></TrackMetaData><TrackURI></TrackURI><RelTime>"
                        + Clock(status.Position) + "</RelTime><AbsTime>" + Clock(status.Position) + "</AbsTime><RelCount>2147483647</RelCount><AbsCount>2147483647</AbsCount>";
                    break;
                case "GetMediaInfo":
                    result = "<NrTracks>1</NrTracks><MediaDuration>" + Clock(status.Duration) + "</MediaDuration><CurrentURI></CurrentURI><CurrentURIMetaData></CurrentURIMetaData>"
                        + "<NextURI></NextURI><NextURIMetaData></NextURIMetaData><PlayMedium>NETWORK</PlayMedium><RecordMedium>NOT_IMPLEMENTED</RecordMedium><WriteStatus>NOT_IMPLEMENTED</WriteStatus>";
                    break;
                case "GetVolume": result = "<CurrentVolume>" + status.Volume + "</CurrentVolume>"; break;
                case "GetMute": result = "<CurrentMute>0</CurrentMute>"; break;
                case "GetProtocolInfo": result = "<Source></Source><Sink>http-get:*:*:*</Sink>"; break;
                case "GetCurrentConnectionIDs": result = "<ConnectionIDs>0</ConnectionIDs>"; break;
                case "GetAppInfo": result = "<PackageName>com.xiaodianshi.tv.yst</PackageName><AppKey></AppKey><Signature></Signature><CurrentSignedIn>0</CurrentSignedIn>"; break;
            }
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">"
                + "<s:Body><u:" + action + "Response xmlns:u=\"" + serviceType + "\">" + result + "</u:" + action + "Response></s:Body></s:Envelope>";
        }

        private void StartPendingUri(string title)
        {
            string uri = _pendingUri;
            var content = _pendingContent;
            _pendingUri = null;
            _pendingContent = null;
            if (string.IsNullOrWhiteSpace(uri)) return;
            if (content != null)
            {
                if (content["title"] == null && !string.IsNullOrWhiteSpace(title)) content["title"] = title;
                var ignored = RunCommandAsync("Play", content);
            }
            else
            {
                var ignored = RunCommandAsync("PlayDirectUrl", new JObject { ["url"] = uri, ["title"] = title ?? "" });
            }
        }

        // Bilibili cast URLs carry the video identity in nva_ext.content.
        internal static JObject NvaExtContent(string url)
        {
            try
            {
                var match = Regex.Match(url ?? "", @"[?&](?:_nva_ext_|nva_ext)=([^&#]+)");
                if (!match.Success) return null;
                return NvaContent(NvaExt.Decode(Uri.UnescapeDataString(match.Groups[1].Value.Replace('+', ' '))));
            }
            catch (Exception) { return null; }
        }

        // The identity sits in "content" (or at the top level of older payloads).
        private static JObject NvaContent(JObject ext)
        {
            if (ext == null) return null;
            var content = ext["content"] as JObject ?? ext;
            foreach (var key in new[] { "aid", "avid", "epid", "epId", "ep_id", "eid", "roomId", "room_id" })
            {
                long value;
                var token = content[key];
                if (token != null && long.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0) return content;
            }
            return null;
        }

        // Ids only: the payload also carries the phone's access key.
        private static string DescribeContent(JObject content)
        {
            if (content == null) return "none";
            var parts = new List<string>();
            foreach (var key in new[] { "aid", "cid", "epid", "epId", "eid", "seasonId", "season_id", "roomId", "seekTs", "sk", "desc" })
                if (content[key] != null && content[key].Type != JTokenType.Object && content[key].Type != JTokenType.Array) parts.Add(key + "=" + content[key]);
            return parts.Count == 0 ? "fields=" + string.Join(",", content.Properties().Select(item => item.Name)) : string.Join(" ", parts);
        }

        private static string XmlValue(string xml, string name)
        {
            if (string.IsNullOrEmpty(xml)) return "";
            var match = Regex.Match(xml, "<(?:\\w+:)?" + Regex.Escape(name.Contains(":") ? name.Substring(name.IndexOf(':') + 1) : name)
                + "(?:\\s[^>]*)?>(.*?)</(?:\\w+:)?" + Regex.Escape(name.Contains(":") ? name.Substring(name.IndexOf(':') + 1) : name) + ">", RegexOptions.Singleline);
            return match.Success ? match.Groups[1].Value.Trim() : "";
        }

        private static string Clock(double seconds)
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, double.IsNaN(seconds) ? 0 : seconds));
            return ((int)time.TotalHours).ToString("00", CultureInfo.InvariantCulture) + ":" + time.Minutes.ToString("00", CultureInfo.InvariantCulture)
                + ":" + time.Seconds.ToString("00", CultureInfo.InvariantCulture);
        }

        private static string SafeHost(string url)
        {
            Uri uri;
            return Uri.TryCreate(url ?? "", UriKind.Absolute, out uri) ? uri.Host : "-";
        }

        // --------------------------------------------------------- commands

        private async Task<JObject> RunCommandAsync(string action, JObject parameters)
        {
            try { return await _command(new CastCommand(action, parameters ?? new JObject())); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("cast-command-failed action=" + action + " error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8"));
                return null;
            }
        }

        private CastStatus SafeStatus()
        {
            try { return _status() ?? new CastStatus(); }
            catch (Exception) { return new CastStatus(); }
        }

        internal async Task OnNvaCommandAsync(NvaSession session, string method, uint counter, JObject parameters)
        {
            PlaybackDiagnosticsLog.Record("cast-nva-command " + method + " #" + counter + " " + Redact(parameters));
            if ((method == "Play" || method == "PlayUrl") && parameters != null)
                PlaybackDiagnosticsLog.Record("cast-nva-fields " + method + " " + string.Join(",", parameters.Properties().Select(item => item.Name + ":" + item.Value.Type)));
            if (method == "GetVolume") { session.SendResult(counter, new JObject { ["volume"] = SafeStatus().Volume }); return; }
            // Acknowledge first: the phone waits for the reply before it shows
            // the remote-control screen.
            session.SendResult(counter, null);
            switch (method)
            {
                case "Play":
                    _lastState = -1;
                    ResetExtras();
                    Broadcast("OnPlayState", new JObject { ["playState"] = 3 });
                    await RunCommandAsync("Play", parameters);
                    break;
                case "PlayUrl":
                    var content = NvaExtContent(parameters?.Value<string>("url"));
                    if (content != null) { _lastState = -1; await RunCommandAsync("Play", content); }
                    else
                    {
                        string url = parameters?.Value<string>("url") ?? "";
                        if (url.Length > 0) await RunCommandAsync("PlayDirectUrl", new JObject { ["url"] = url, ["title"] = parameters?.Value<string>("title") ?? "" });
                    }
                    break;
                case "SwitchQn":
                    await RunCommandAsync("SwitchQn", parameters);
                    ResetExtras();
                    break;
                case "Pause": case "Resume": case "Stop": case "Seek": case "SwitchDanmaku": case "SetVolume": case "SwitchSpeed":
                    var reply = await RunCommandAsync(method, parameters);
                    if (method == "SwitchDanmaku") Broadcast("OnDanmakuSwitch", new JObject { ["open"] = parameters?.Value<bool?>("open") ?? true });
                    if (method == "SwitchSpeed" && reply != null) Broadcast("SpeedChanged", reply);
                    break;
            }
        }

        private static string Redact(JObject parameters)
        {
            if (parameters == null) return "";
            var copy = (JObject)parameters.DeepClone();
            foreach (var name in new[] { "accessKey", "access_key", "accessCode", "sessionId", "biz_session_id", "mobile_access_key", "url" })
                if (copy[name] != null) copy[name] = "***";
            string text = copy.ToString(Formatting.None);
            return text.Length > 400 ? text.Substring(0, 400) : text;
        }

        private void Broadcast(string action, JObject content)
        {
            List<NvaSession> sessions;
            lock (_sync) sessions = _sessions.ToList();
            foreach (var session in sessions) session.SendCommand(action, content);
        }

        private void SendState(NvaSession session, bool force)
        {
            var status = SafeStatus();
            if (status.State <= 0) return;
            session.SendCommand("OnPlayState", new JObject { ["playState"] = status.State });
            if (status.Duration > 0)
                session.SendCommand("OnProgress", new JObject { ["duration"] = (long)status.Duration, ["position"] = (long)status.Position });
        }

        private void OnTick(object state)
        {
            if (_disposed) return;
            List<NvaSession> sessions;
            lock (_sync) sessions = _sessions.ToList();
            if (++_ticks % 30 == 0) { var ignored = NotifyAsync("ssdp:alive"); }
            if (sessions.Count == 0) return;
            foreach (var session in sessions) session.SendPing();
            var status = SafeStatus();
            if (status.State > 0 && status.State != _lastState)
            {
                _lastState = status.State;
                Broadcast("OnPlayState", new JObject { ["playState"] = status.State });
            }
            if (status.State == 4 || status.State == 5)
            {
                Broadcast("OnProgress", new JObject { ["duration"] = (long)Math.Max(0, status.Duration), ["position"] = (long)Math.Max(0, status.Position) });
                BroadcastExtras(status, false);
            }
        }

        private string _sentQuality, _sentEpisode;
        private double? _sentSpeed;
        private bool? _sentDanmaku;

        private void ResetExtras()
        {
            _sentQuality = _sentEpisode = null;
            _sentSpeed = null;
            _sentDanmaku = null;
        }

        // Sent whenever they change on either side (phone command or Xbox UI),
        // so the phone's speed / quality / danmaku controls stay in sync.
        private void BroadcastExtras(CastStatus status, bool force)
        {
            if (status.Episode != null)
            {
                string episode = status.Episode.ToString(Formatting.None);
                if (force || episode != _sentEpisode) { _sentEpisode = episode; Broadcast("OnEpisodeSwitch", status.Episode); }
            }
            if (status.Quality != null)
            {
                string quality = status.Quality.ToString(Formatting.None);
                if (force || quality != _sentQuality) { _sentQuality = quality; Broadcast("OnQnSwitch", status.Quality); }
            }
            if (status.Speed.HasValue && (force || status.Speed != _sentSpeed))
            {
                _sentSpeed = status.Speed;
                Broadcast("SpeedChanged", new JObject { ["currSpeed"] = status.Speed.Value, ["supportSpeedList"] = new JArray(0.5, 0.75, 1.0, 1.25, 1.5, 2.0) });
            }
            if (status.Danmaku.HasValue && (force || status.Danmaku != _sentDanmaku))
            {
                _sentDanmaku = status.Danmaku;
                Broadcast("OnDanmakuSwitch", new JObject { ["open"] = status.Danmaku.Value });
            }
        }

        // ------------------------------------------------------------ helpers

        internal static string LanAddress()
        {
            try
            {
                var adapter = NetworkInformation.GetInternetConnectionProfile()?.NetworkAdapter?.NetworkAdapterId;
                var candidates = NetworkInformation.GetHostNames()
                    .Where(host => host.Type == HostNameType.Ipv4 && host.IPInformation?.NetworkAdapter != null).ToList();
                var preferred = candidates.FirstOrDefault(host => adapter.HasValue && host.IPInformation.NetworkAdapter.NetworkAdapterId == adapter.Value)
                    ?? candidates.FirstOrDefault();
                return preferred?.CanonicalName;
            }
            catch (Exception) { return null; }
        }

        private static string HttpDate() => DateTimeOffset.UtcNow.ToString("r", CultureInfo.InvariantCulture);

        // One NVA control connection. Frames (big-endian):
        //   command  E0 nn <counter u32> 01 07 "Command" <len u8> <method> [<len u32> <json>]   nn = 2 or 3
        //   reply    C0 00 <counter u32>   |   C0 01 <counter u32> <len u32> <json>
        //   ping     E4 00 <counter u32>
        internal sealed class NvaSession
        {
            private readonly CastReceiver _owner;
            private readonly Stream _input, _output;
            private readonly SemaphoreSlim _write = new SemaphoreSlim(1, 1);
            private int _counter;
            private volatile bool _closed;
            internal string Remote { get; }

            internal NvaSession(CastReceiver owner, Stream input, Stream output, string remote)
            { _owner = owner; _input = input; _output = output; Remote = remote; }

            internal async Task RunAsync()
            {
                var buffer = new List<byte>();
                var chunk = new byte[4096];
                while (!_closed)
                {
                    int read = await _input.ReadAsync(chunk, 0, chunk.Length);
                    if (read <= 0) break;
                    for (int i = 0; i < read; ++i) buffer.Add(chunk[i]);
                    if (buffer.Count > 4 << 20) break;
                    int used = Parse(buffer);
                    if (used > 0) buffer.RemoveRange(0, used);
                }
            }

            private static uint U32(List<byte> data, int index)
                => ((uint)data[index] << 24) | ((uint)data[index + 1] << 16) | ((uint)data[index + 2] << 8) | data[index + 3];

            // Returns the number of bytes consumed; incomplete frames wait.
            private int Parse(List<byte> data)
            {
                int index = 0;
                while (data.Count - index >= 6)
                {
                    byte kind = data[index], count = data[index + 1];
                    uint counter = U32(data, index + 2);
                    if (kind == 0xE4 && count == 0) { index += 6; continue; }
                    if (kind == 0xC0)
                    {
                        if (count == 0) { index += 6; continue; }
                        if (count != 1) { ++index; continue; }
                        if (data.Count - index < 10) break;
                        uint length = U32(data, index + 6);
                        if (length > 1 << 20) { ++index; continue; }
                        if (data.Count - index - 10 < length) break;
                        index += 10 + (int)length;
                        continue;
                    }
                    if (kind != 0xE0 || (count != 2 && count != 3)) { ++index; continue; }
                    if (data.Count - index < 16) break;
                    if (data[index + 6] != 1 || data[index + 7] != 7
                        || Encoding.ASCII.GetString(data.GetRange(index + 8, 7).ToArray()) != "Command") { ++index; continue; }
                    int methodLength = data[index + 15];
                    if (data.Count - index - 16 < methodLength + (count == 3 ? 4 : 0)) break;
                    string method = Encoding.UTF8.GetString(data.GetRange(index + 16, methodLength).ToArray());
                    int next = index + 16 + methodLength;
                    JObject parameters = new JObject();
                    if (count == 3)
                    {
                        uint length = U32(data, next);
                        if (length > 1 << 20) { ++index; continue; }
                        if (data.Count - next - 4 < length) break;
                        string json = Encoding.UTF8.GetString(data.GetRange(next + 4, (int)length).ToArray());
                        next += 4 + (int)length;
                        try { parameters = JObject.Parse(json); }
                        catch (Exception) { parameters = new JObject(); }
                    }
                    index = next;
                    var ignored = _owner.OnNvaCommandAsync(this, method, counter, parameters);
                }
                return index;
            }

            private static void PutU32(List<byte> bytes, uint value)
            {
                bytes.Add((byte)(value >> 24)); bytes.Add((byte)(value >> 16)); bytes.Add((byte)(value >> 8)); bytes.Add((byte)value);
            }

            internal void SendResult(uint counter, JObject content)
            {
                var bytes = new List<byte> { 0xC0, (byte)(content == null ? 0 : 1) };
                PutU32(bytes, counter);
                if (content != null)
                {
                    var json = Encoding.UTF8.GetBytes(content.ToString(Formatting.None));
                    PutU32(bytes, (uint)json.Length); bytes.AddRange(json);
                }
                Send(bytes);
            }

            internal void SendPing()
            {
                var bytes = new List<byte> { 0xE4, 0x00 };
                PutU32(bytes, unchecked((uint)Interlocked.Increment(ref _counter)));
                Send(bytes);
            }

            internal void SendCommand(string action, JObject content)
            {
                var name = Encoding.ASCII.GetBytes(action);
                var bytes = new List<byte> { 0xE0, (byte)(content == null ? 2 : 3) };
                PutU32(bytes, unchecked((uint)Interlocked.Increment(ref _counter)));
                bytes.Add(1); bytes.Add(7); bytes.AddRange(Encoding.ASCII.GetBytes("Command"));
                bytes.Add((byte)name.Length); bytes.AddRange(name);
                if (content != null)
                {
                    var json = Encoding.UTF8.GetBytes(content.ToString(Formatting.None));
                    PutU32(bytes, (uint)json.Length); bytes.AddRange(json);
                }
                Send(bytes);
            }

            private async void Send(List<byte> bytes)
            {
                if (_closed) return;
                await _write.WaitAsync();
                try
                {
                    var array = bytes.ToArray();
                    await _output.WriteAsync(array, 0, array.Length);
                    await _output.FlushAsync();
                }
                catch (Exception) { _closed = true; }
                finally { _write.Release(); }
            }

            internal void Close() => _closed = true;
        }
    }

    internal sealed class CastCommand
    {
        internal CastCommand(string action, JObject parameters) { Action = action; Parameters = parameters; }
        internal string Action { get; }
        internal JObject Parameters { get; }
    }

    // playState codes the phone understands: 3 loading, 4 playing, 5 paused, 7 stopped.
    internal sealed class CastStatus
    {
        internal int State { get; set; }
        internal double Position { get; set; }
        internal double Duration { get; set; }
        internal int Volume { get; set; } = 50;
        // Official-cast extras the phone needs before it enables its speed,
        // quality and danmaku controls (null when not known).
        internal double? Speed { get; set; }
        internal bool? Danmaku { get; set; }
        internal JObject Quality { get; set; }
        internal JObject Episode { get; set; }
    }

    // The phone's "_nva_ext_" payload (in the URI query or the DIDL longDescription):
    // AES-128-CBC with a fixed key/IV over deflated JSON, base64url-encoded; older
    // clients send hex without deflate, or plain JSON. Protocol facts from public
    // analyses (xfangfang's NVA notes, DanmuTV); implementation is our own.
    internal static class NvaExt
    {
        private const string Key = "1pzhA828t4i.6Oq@";

        internal static JObject Decode(string value)
        {
            try
            {
                string text = (value ?? "").Trim();
                if (text.Length == 0) return null;
                if (text.IndexOf('%') >= 0) text = Uri.UnescapeDataString(text);
                if (text.StartsWith("{", StringComparison.Ordinal)) return JObject.Parse(text);
                foreach (var cipher in new[] { Base64Url(text), Hex(text) })
                {
                    var plain = Decrypt(cipher);
                    if (plain == null) continue;
                    foreach (var candidate in new[] { Inflate(plain), plain })
                        if (candidate != null && candidate.Length > 0 && candidate[0] == (byte)'{')
                            return JObject.Parse(Encoding.UTF8.GetString(candidate, 0, candidate.Length));
                }
            }
            catch (Exception) { }
            return null;
        }

        private static byte[] Base64Url(string text)
        {
            try
            {
                var s = new StringBuilder(text.Length + 3);
                foreach (char c in text) if (!char.IsWhiteSpace(c)) s.Append(c == '-' ? '+' : c == '_' ? '/' : c);
                while (s.Length % 4 != 0) s.Append('=');
                return Convert.FromBase64String(s.ToString());
            }
            catch (Exception) { return null; }
        }

        private static byte[] Hex(string text)
        {
            if (text.Length % 2 != 0) return null;
            var bytes = new byte[text.Length / 2];
            for (int i = 0; i < bytes.Length; ++i)
                if (!byte.TryParse(text.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i])) return null;
            return bytes;
        }

        private static byte[] Decrypt(byte[] cipher)
        {
            if (cipher == null || cipher.Length == 0 || cipher.Length % 16 != 0) return null;
            try
            {
                var provider = Windows.Security.Cryptography.Core.SymmetricKeyAlgorithmProvider.OpenAlgorithm(
                    Windows.Security.Cryptography.Core.SymmetricAlgorithmNames.AesCbcPkcs7);
                var keyBuffer = Windows.Security.Cryptography.CryptographicBuffer.ConvertStringToBinary(Key, Windows.Security.Cryptography.BinaryStringEncoding.Utf8);
                var key = provider.CreateSymmetricKey(keyBuffer);
                var plain = Windows.Security.Cryptography.Core.CryptographicEngine.Decrypt(key,
                    Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(cipher), keyBuffer);
                byte[] bytes;
                Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(plain, out bytes);
                return bytes;
            }
            catch (Exception) { return null; }
        }

        // Raw deflate, or zlib-wrapped (0x78 header).
        private static byte[] Inflate(byte[] data)
        {
            if (data == null || data.Length < 2) return null;
            int offset = data[0] == 0x78 && (data[0] * 256 + data[1]) % 31 == 0 ? 2 : 0;
            try
            {
                using (var input = new MemoryStream(data, offset, data.Length - offset))
                using (var deflate = new System.IO.Compression.DeflateStream(input, System.IO.Compression.CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    deflate.CopyTo(output);
                    return output.ToArray();
                }
            }
            catch (Exception) { return null; }
        }
    }
}
