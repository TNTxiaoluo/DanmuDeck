using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;
using Windows.Security.Credentials;
using Windows.Storage;
using Windows.Storage.Streams;

namespace BiliXbox.Services
{
    // Link to the DanmuDeck Relay Android app. A retail Xbox cannot accept
    // inbound LAN connections, so the phone hosts the 「我的小电视」 cast target
    // and this app connects out to it: the relay announces itself by SSDP
    // multicast (urn:danmudeck:relay:1) or the user enters its LAN IP.
    // The console opens ws://<relay>:9959/dd,
    // pairs once with a 6-digit code shown on screen (or authenticates with the
    // stored key), then receives the same CastCommand actions as CastReceiver
    // and reports playback state every second. Protocol: Services/RelayProtocol.cs.
    internal sealed class RelayLink : IDisposable
    {
        private const string SsdpAddress = "239.255.255.250";
        private const string SsdpPort = "1900";
        private const string EnabledKey = "relayReceiveEnabled";
        private const string DeviceIdKey = "relayDeviceId";
        private const string PairedIdKey = "relayPairedId";
        private const string PairedNameKey = "relayPairedName", PairedPlatformKey = "relayPairedPlatform";
        private const string PairedAddressKey = "relayPairedAddress";
        private const string VaultResource = "DanmuDeck.Relay";

        private enum LinkState { None, Hello, Pairing, Challenged, Online }

        // ------------------------------------------------------------ settings

        internal static bool Enabled
        {
            get
            {
                try { return !(ApplicationData.Current.LocalSettings.Values[EnabledKey] is bool value) || value; }
                catch (Exception) { return true; }
            }
            set { try { ApplicationData.Current.LocalSettings.Values[EnabledKey] = value; } catch (Exception) { } }
        }

        // Only Xbox uses the relay: retail Xbox cannot accept inbound LAN connections,
        // while 弹幕舱 for Windows receives casts directly (CastReceiver).
        internal static bool Supported => !DeviceLabel.IsDesktop || RetailSimulation.ForceXbox;

        internal static string Platform => DeviceLabel.IsDesktop && !RetailSimulation.ForceXbox ? "windows" : "xbox";

        private static string Setting(string key)
        {
            try { return ApplicationData.Current.LocalSettings.Values[key] as string ?? ""; }
            catch (Exception) { return ""; }
        }

        private static void SetSetting(string key, string value)
        {
            try
            {
                if (value == null) ApplicationData.Current.LocalSettings.Values.Remove(key);
                else ApplicationData.Current.LocalSettings.Values[key] = value;
            }
            catch (Exception) { }
        }

        private static string DeviceId
        {
            get
            {
                string id = Setting(DeviceIdKey);
                if (id.Length == 0) SetSetting(DeviceIdKey, id = Guid.NewGuid().ToString("N"));
                return id;
            }
        }

        internal static string PairedRelayId => Setting(PairedIdKey);
        internal static string PairedRelayName => Setting(PairedNameKey);
        // "android" or "windows" (relays before 0.2 did not say: android).
        internal static string PairedRelayPlatform => Setting(PairedPlatformKey) == "windows" ? "windows" : "android";
        // 手机 / 电脑: what the paired relay runs on, for messages and the 传到手机 button.
        internal static string RelayDeviceWord => PairedRelayPlatform == "windows" ? "电脑" : "手机";
        internal static bool IsPaired => PairedRelayId.Length > 0;

        private static string DeviceName
        {
            get
            {
                try
                {
                    string name = new Windows.Security.ExchangeActiveSyncProvisioning.EasClientDeviceInformation().FriendlyName;
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
                catch (Exception) { }
                return Platform == "xbox" ? "Xbox" : "Windows";
            }
        }

        private static byte[] LoadKey(string relayId)
        {
            try
            {
                var credential = new PasswordVault().Retrieve(VaultResource, relayId);
                credential.RetrievePassword();
                return Convert.FromBase64String(credential.Password);
            }
            catch (Exception) { return null; }
        }

        private static void SaveKey(string relayId, byte[] key)
        {
            ClearKeys();
            new PasswordVault().Add(new PasswordCredential(VaultResource, relayId, Convert.ToBase64String(key)));
        }

        private static void ClearKeys()
        {
            try
            {
                var vault = new PasswordVault();
                foreach (var credential in vault.FindAllByResource(VaultResource)) vault.Remove(credential);
            }
            catch (Exception) { }
        }

        internal static void ForgetPairing()
        {
            ClearKeys();
            SetSetting(PairedIdKey, null);
            SetSetting(PairedNameKey, null);
            SetSetting(PairedPlatformKey, null);
            SetSetting(PairedAddressKey, null);
        }

        // ------------------------------------------------------------ instance

        private readonly Func<CastCommand, Task<JObject>> _command;
        private readonly Func<CastStatus> _status;
        private readonly object _sync = new object();
        private readonly SemaphoreSlim _write = new SemaphoreSlim(1, 1);
        private DatagramSocket _ssdp;
        private Timer _timer;
        private MessageWebSocket _socket;
        private DataWriter _writer;
        private LinkState _state;
        private string _relayId = "", _relayName = "", _relayAddress = "", _nonceD = "", _nonceR = "", _relayPlatform = "android";
        private TaskCompletionSource<string> _manualConnect;
        private DateTimeOffset _handshakeDeadline;
        private string _code;
        private int _failures;
        private bool _disposed;
        private volatile bool _foreground = true;
        private DateTimeOffset _nextAttempt = DateTimeOffset.MinValue, _pairCooldown = DateTimeOffset.MinValue, _lastPing;
        private TimeSpan _backoff = TimeSpan.FromSeconds(1);
        private string _lastStatus;
        private int _ticks;
        // LAN scan (see ScanAsync).
        private CancellationTokenSource _scan;
        private bool _probe, _probeReconnectOnly;
        private RelayProtocol.ScanReply _probeReply;
        private int _reconnectMisses;
        private DateTimeOffset _nextBackgroundScan = DateTimeOffset.MinValue;
        private TimeSpan _backgroundScanGap = TimeSpan.FromMinutes(1);

        internal RelayLink(Func<CastCommand, Task<JObject>> command, Func<CastStatus> status)
        {
            _command = command ?? throw new ArgumentNullException(nameof(command));
            _status = status ?? throw new ArgumentNullException(nameof(status));
        }

        // Raised on a worker thread.
        internal event Action<string, string> PairingCodeShown;   // code, relay name
        internal event Action<string> PairingSucceeded;            // relay name
        internal event Action<string> PairingClosed;               // reason (null: cancelled on the phone)
        internal event Action StateChanged;

        internal bool Online { get { lock (_sync) return _state == LinkState.Online; } }
        internal string RelayName { get { lock (_sync) return _relayName; } }
        internal string RelayAddress { get { lock (_sync) return _relayAddress; } }
        internal string DiscoveryFailure { get; private set; } = "";
        internal string Failure { get; private set; } = "";
        internal string ScanStatus { get; private set; } = "";
        internal bool Scanning { get { lock (_sync) return _scan != null; } }
        internal static string LastPairedAddress => Setting(PairedAddressKey);
        internal string ConnectionStage
        {
            get
            {
                lock (_sync)
                {
                    if (_state == LinkState.Hello) return (_writer == null ? "正在连接 " : "正在等待中转响应 ") + _relayAddress;
                    if (_state == LinkState.Challenged) return "正在验证配对";
                    if (_state == LinkState.Pairing) return "等待输入配对码";
                    return "";
                }
            }
        }

        internal async Task StartAsync()
        {
            // Direct connections and reconnects must work even when the OS
            // cannot bind the multicast socket.
            _relayAddress = LastPairedAddress;
            _timer = new Timer(OnTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            Current = this;
            DatagramSocket ssdp = null;
            try
            {
                // Test builds only (tools/Retail-Sandbox.ps1): a retail console
                // never receives the multicast.
                if (RetailSimulation.BlockMulticast) throw new InvalidOperationException("ssdp disabled by retail-sim.json");
                ssdp = new DatagramSocket();
                // Share udp/1900 with CastReceiver and the system's SSDP listener.
                ssdp.Control.MulticastOnly = true;
                ssdp.MessageReceived += OnSsdpMessage;
                await ssdp.BindServiceNameAsync(SsdpPort);
                if (_disposed) return;
                ssdp.JoinMulticastGroup(new HostName(SsdpAddress));
                _ssdp = ssdp;
                ssdp = null;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                DiscoveryFailure = "自动发现无法启动（" + ex.HResult.ToString("X8") + "），请手动连接";
                PlaybackDiagnosticsLog.Record("relay-start-failed stage=ssdp hresult=" + ex.HResult.ToString("X8"));
            }
            finally { ssdp?.Dispose(); }
            if (_disposed) return;
            PlaybackDiagnosticsLog.Record("relay-listening ssdp=" + (_ssdp != null) + " paired=" + IsPaired + " platform=" + Platform);
            StateChanged?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Current == this) Current = null;
            var timer = _timer; _timer = null;
            try { timer?.Dispose(); } catch (Exception) { }
            var ssdp = _ssdp; _ssdp = null;
            try { ssdp?.Dispose(); } catch (Exception) { }
            StopScan();
            Close("dispose", false);
        }

        internal void SetForeground(bool foreground)
        {
            _foreground = foreground;
            if (Online) Send(new JObject { ["t"] = "focus", ["foreground"] = foreground });
        }

        // The user dismissed the code on the console.
        internal void CancelPairing()
        {
            lock (_sync) if (_state != LinkState.Pairing) return;
            _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(30);
            Close("pairing-cancelled", false);
        }

        internal void Unpair()
        {
            ForgetPairing();
            Close("unpaired", false);
            StateChanged?.Invoke();
        }

        // ------------------------------------------------------------ discovery

        private void OnSsdpMessage(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                string text;
                text = ReadUtf8(args.GetDataReader());
                var announcement = RelayProtocol.ParseNotify(text, args.RemoteAddress?.CanonicalName);
                if (announcement == null || _disposed || !Enabled) return;
                var now = DateTimeOffset.UtcNow;
                bool known = announcement.Id == PairedRelayId;
                lock (_sync)
                {
                    if (_disposed || _state != LinkState.None) return;
                    if (known) { if (now < _nextAttempt) return; }
                    else if (!RelayProtocol.WantsPairing(announcement, Platform) || now < _pairCooldown) return;
                    _state = LinkState.Hello;
                }
                var ignored = ConnectAsync(announcement.Address, announcement.Port, announcement.Id, announcement.Name);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { PlaybackDiagnosticsLog.Record("relay-ssdp-failed hresult=" + ex.HResult.ToString("X8")); }
        }

        // ------------------------------------------------------------ connection

        // A successful TCP upgrade alone is not a successful handshake. Wait
        // for the code prompt or verified re-authentication before returning.
        internal Task<string> ConnectManualAsync(string address)
        {
            address = address?.Trim();
            if (!RelayProtocol.IsLanAddress(address))
                return Task.FromResult("请输入手机或电脑的局域网 IPv4 地址，不要带网址或端口。");
            // The user's address wins over a running scan.
            StopScan();
            bool probing;
            lock (_sync) probing = _probe;
            if (probing) CancelManualConnect();
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                if (_disposed || !Enabled || !Supported) return Task.FromResult("请先开启中转接收并保存设置。");
                if (_state == LinkState.Online) return Task.FromResult("中转已在线，如需更换请先取消配对。");
                if (_state != LinkState.None) return Task.FromResult("已有连接正在建立，请稍后重试。");
                _state = LinkState.Hello;
                _manualConnect = ready;
            }
            // Leave the stored identity intact. A new relay supplies its ID in
            // pair_begin. An existing relay must prove possession of its key.
            _ = ConnectAsync(address, RelayProtocol.RelayPort, "", address);
            return ready.Task;
        }

        internal void CancelManualConnect()
        {
            MessageWebSocket socket;
            lock (_sync) socket = _manualConnect != null ? _socket : null;
            if (socket != null) Close("cancelled", false, socket, handshakeOnly: true);
        }

        private void CompleteManualConnect(string error)
        {
            // Called with _sync held. Continuations always run asynchronously.
            _manualConnect?.TrySetResult(error);
            _manualConnect = null;
        }

        // ------------------------------------------------------------ LAN scan

        // The settings panel is open and no relay is online: sweep the subnet
        // every 3 s until the panel closes (StopScan), so opening 「添加设备」
        // on the relay at any time still pops the code here.
        internal void StartPairingScan() => StartScan(Timeout.InfiniteTimeSpan, false);

        internal void StopScan()
        {
            CancellationTokenSource scan;
            lock (_sync) { scan = _scan; _scan = null; }
            if (scan == null) return;
            try { scan.Cancel(); } catch (Exception) { }
            CancelManualConnect();
        }

        private void ResetReconnectScan()
        {
            // Called with _sync held.
            _reconnectMisses = 0;
            ScanStatus = "";
            _nextBackgroundScan = DateTimeOffset.MinValue;
            _backgroundScanGap = TimeSpan.FromMinutes(1);
        }

        private void StartScan(TimeSpan duration, bool reconnectOnly)
        {
            var scan = new CancellationTokenSource();
            lock (_sync)
            {
                if (_disposed || _scan != null || _state == LinkState.Online || !Enabled || !Supported) { scan.Dispose(); return; }
                _scan = scan;
            }
            ScanStatus = reconnectOnly ? "" : "正在扫描局域网里的中转…";
            StateChanged?.Invoke();
            var until = duration == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : DateTimeOffset.UtcNow + duration;
            _ = ScanAsync(scan, until, reconnectOnly);
        }

        private async Task ScanAsync(CancellationTokenSource scan, DateTimeOffset until, bool reconnectOnly)
        {
            var token = scan.Token;
            var responders = new List<string>();
            bool found = false, pairingSeen = false;
            string result = "";
            int round = 0;
            try
            {
                PlaybackDiagnosticsLog.Record("relay-scan-start reconnectOnly=" + reconnectOnly);
                while (!token.IsCancellationRequested && !_disposed && Enabled && !Online)
                {
                    // Full sweep on the first round and every ~15 s; between
                    // sweeps only the hosts that answered are asked again.
                    if (round % 4 == 0 || responders.Count == 0)
                    {
                        string local = LocalIPv4(out int prefix);
                        if (local == null) { result = "没有找到本机的局域网 IPv4 地址，请检查网络。"; break; }
                        var hosts = RelayProtocol.ScanHosts(local, prefix);
                        responders = await SweepAsync(hosts, token);
                        PlaybackDiagnosticsLog.Record("relay-scan-sweep local=" + local + "/" + prefix + " hosts=" + hosts.Count + " open=" + responders.Count);
                    }
                    foreach (string host in responders)
                    {
                        if (token.IsCancellationRequested || Online) break;
                        var reply = await ProbeAsync(host, reconnectOnly, token);
                        PlaybackDiagnosticsLog.Record("relay-scan-probe reply=" + reply);
                        if (reply == RelayProtocol.ScanReply.Pairing) pairingSeen = true;
                        if (Online || reply == RelayProtocol.ScanReply.Pairing && !reconnectOnly) { found = true; break; }
                    }
                    if (found || DateTimeOffset.UtcNow >= until) break;
                    ScanStatus = responders.Count > 0
                        ? "已找到中转 " + string.Join("、", responders) + "，请在中转上点「添加设备」…"
                        : "正在扫描局域网里的中转…（暂未找到，中转打开后会自动出现）";
                    StateChanged?.Invoke();
                    await Task.Delay(3000, token);
                    ++round;
                }
                if (!found && !Online && result.Length == 0 && !reconnectOnly)
                    result = responders.Count > 0
                        ? "找到中转 " + string.Join("、", responders) + "，但它没有在等待配对。请在中转上点「添加设备」后重新打开设置，或手动输入中转显示的 IP。"
                        : "没找到中转，可手动输入中转显示的 IP。";
            }
            catch (OperationCanceledException) { result = ""; }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("relay-scan-failed error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8"));
                result = reconnectOnly ? "" : "扫描失败（" + ex.HResult.ToString("X8") + "），可手动输入中转显示的 IP。";
            }
            finally
            {
                lock (_sync) if (_scan == scan) _scan = null;
                scan.Dispose();
            }
            PlaybackDiagnosticsLog.Record("relay-scan-end found=" + found + " online=" + Online + " pairingSeen=" + pairingSeen + " open=" + responders.Count);
            ScanStatus = found || Online ? "" : result;
            StateChanged?.Invoke();
        }

        // The private IPv4 of the adapter that carries the internet profile,
        // else the first private IPv4 with a known prefix.
        private static string LocalIPv4(out int prefix)
        {
            prefix = 0;
            string fallback = null;
            int fallbackPrefix = 0;
            Guid? adapter = null;
            try { adapter = NetworkInformation.GetInternetConnectionProfile()?.NetworkAdapter?.NetworkAdapterId; }
            catch (Exception) { }
            foreach (var host in NetworkInformation.GetHostNames())
            {
                try
                {
                    if (host.Type != HostNameType.Ipv4 || host.IPInformation?.PrefixLength == null) continue;
                    string address = host.CanonicalName;
                    if (!RelayProtocol.IsLanAddress(address)) continue;
                    int length = host.IPInformation.PrefixLength.Value;
                    if (adapter.HasValue && host.IPInformation.NetworkAdapter?.NetworkAdapterId == adapter.Value) { prefix = length; return address; }
                    if (fallback == null) { fallback = address; fallbackPrefix = length; }
                }
                catch (Exception) { }
            }
            prefix = fallbackPrefix;
            return fallback;
        }

        // Outbound TCP connects only; ~6 s for a /24 at 48 in flight.
        private async Task<List<string>> SweepAsync(List<string> hosts, CancellationToken token)
        {
            var open = new bool[hosts.Count];
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            using (var gate = new SemaphoreSlim(RelayProtocol.ScanConcurrency))
            {
                var tasks = new List<Task>(hosts.Count);
                for (int i = 0; i < hosts.Count; i++)
                {
                    int index = i;
                    tasks.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync(token);
                        try
                        {
                            if (DateTimeOffset.UtcNow < deadline) open[index] = await PortOpenAsync(hosts[index], token);
                        }
                        finally { gate.Release(); }
                    }));
                }
                try { await Task.WhenAll(tasks); }
                catch (OperationCanceledException) { }
            }
            token.ThrowIfCancellationRequested();
            var found = new List<string>();
            for (int i = 0; i < hosts.Count; i++) if (open[i]) found.Add(hosts[i]);
            return found;
        }

        private static async Task<bool> PortOpenAsync(string host, CancellationToken token)
        {
            using (var socket = new StreamSocket())
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(RelayProtocol.ScanConnectTimeoutMs);
                try
                {
                    await socket.ConnectAsync(new HostName(host), RelayProtocol.RelayPort.ToString(CultureInfo.InvariantCulture)).AsTask(timeout.Token);
                    return true;
                }
                catch (Exception) { return false; }
            }
        }

        // A WebSocket hello to a host that accepted TCP 9959: the reply tells
        // a relay waiting to pair (the code is shown at once), the paired
        // relay (authenticated with the stored key, address saved), an idle
        // relay, or something else.
        private async Task<RelayProtocol.ScanReply> ProbeAsync(string host, bool reconnectOnly, CancellationToken token)
        {
            // Another connection (SSDP, manual) may be mid-handshake.
            Task<string> ready = null;
            for (int i = 0; ready == null; i++)
            {
                lock (_sync)
                {
                    if (_disposed || _state == LinkState.Online || _state == LinkState.Pairing) return RelayProtocol.ScanReply.None;
                    if (_state == LinkState.None)
                    {
                        _state = LinkState.Hello;
                        _probe = true;
                        _probeReconnectOnly = reconnectOnly;
                        _probeReply = RelayProtocol.ScanReply.None;
                        _manualConnect = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                        ready = _manualConnect.Task;
                    }
                }
                if (ready != null) break;
                if (i >= 40) return RelayProtocol.ScanReply.None;
                await Task.Delay(250, token);
            }
            try
            {
                _ = ConnectAsync(host, RelayProtocol.RelayPort, "", host, quick: true);
                using (token.Register(CancelManualConnect)) await ready;
            }
            finally
            {
                lock (_sync) _probe = false;
            }
            lock (_sync) return _probeReply;
        }

        // UnconsumedBufferLength counts bytes, ReadString counts characters: decode
        // the bytes so names and titles in Chinese do not break the read.
        private static string ReadUtf8(DataReader reader)
        {
            using (reader)
            {
                var bytes = new byte[reader.UnconsumedBufferLength];
                reader.ReadBytes(bytes);
                return System.Text.Encoding.UTF8.GetString(bytes, 0, bytes.Length);
            }
        }

        private async Task ConnectAsync(string address, int port, string relayId, string relayName, bool quick = false)
        {
            MessageWebSocket socket = null;
            try
            {
                lock (_sync)
                {
                    if (_disposed || _state != LinkState.Hello) return;
                    Failure = "";
                    _relayId = relayId;
                    _relayName = relayName ?? "";
                    _relayAddress = address;
                    _nonceD = RelayProtocol.Nonce();
                    _nonceR = "";
                    _code = null;
                    _failures = 0;
                    _socket = socket = new MessageWebSocket();
                    socket.Control.MessageType = SocketMessageType.Utf8;
                    socket.MessageReceived += OnMessage;
                    socket.Closed += (s, e) => Close("closed " + e.Code, true, socket);
                    // Scan probes target hosts already known to answer on 9959.
                    _handshakeDeadline = DateTimeOffset.UtcNow.AddSeconds(quick ? 6 : 12);
                }
                StateChanged?.Invoke();
                var connect = socket.ConnectAsync(new Uri("ws://" + address + ":" + port.ToString(CultureInfo.InvariantCulture) + "/dd")).AsTask();
                if (await Task.WhenAny(connect, Task.Delay(quick ? 3000 : 6000)) != connect) throw new TimeoutException();
                await connect;
                lock (_sync) { if (_socket != socket) return; _writer = new DataWriter(socket.OutputStream); }
                StateChanged?.Invoke();
                PlaybackDiagnosticsLog.Record("relay-connected address=" + address + " manual=" + (relayId.Length == 0));
                if (!await SendAsync(new JObject
                {
                    ["t"] = "hello", ["deviceId"] = DeviceId, ["platform"] = Platform, ["name"] = DeviceName,
                    ["appVersion"] = AppVersionInfo.DisplayVersion, ["nonce"] = _nonceD
                }, socket)) Close("hello-failed", true, socket, "发送配对请求失败，请重试。");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("relay-connect-failed address=" + address + " error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8"));
                string cause = ex is TimeoutException ? "连接超时" : "无法连接（" + ex.HResult.ToString("X8") + "）";
                Close("connect-failed", true, socket, cause + "，请检查中转 IP、同一局域网和 TCP 9959。");
            }
        }

        private void Close(string reason, bool retry, MessageWebSocket expected = null, string error = null, bool handshakeOnly = false)
        {
            MessageWebSocket socket;
            DataWriter writer;
            bool wasPairing;
            lock (_sync)
            {
                if (expected != null && _socket != expected) return;
                bool handshaking = _state == LinkState.Hello || _state == LinkState.Challenged;
                if (handshakeOnly && !handshaking) return;
                if (error == null && handshaking && retry) error = "连接中断，请确认中转已打开「添加设备」。";
                Failure = error ?? "";
                CompleteManualConnect(error ?? "连接已取消。");
                socket = _socket; _socket = null;
                writer = _writer; _writer = null;
                wasPairing = _state == LinkState.Pairing;
                _state = LinkState.None;
                _code = null;
                _lastStatus = null;
                if (retry)
                {
                    _nextAttempt = DateTimeOffset.UtcNow + _backoff;
                    _backoff = TimeSpan.FromSeconds(Math.Min(30, _backoff.TotalSeconds * 2));
                }
            }
            if (socket == null) { if (error != null) StateChanged?.Invoke(); return; }
            if (retry && wasPairing) _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(5);
            try { writer?.DetachStream(); } catch (Exception) { }
            try { socket.Close(1000, "bye"); } catch (Exception) { }
            try { socket.Dispose(); } catch (Exception) { }
            PlaybackDiagnosticsLog.Record("relay-closed reason=" + reason);
            if (wasPairing) PairingClosed?.Invoke(error ?? (reason == "pair-cancel" || reason == "pairing-cancelled" ? null
                : reason == "pair-attempts" ? "配对码错误次数过多，请在 DanmuDeck Relay 里重新开始配对。" : "与 DanmuDeck Relay 的连接已断开。"));
            StateChanged?.Invoke();
        }

        private async void Send(JObject message) => await SendAsync(message);

        private async Task<bool> SendAsync(JObject message, MessageWebSocket expected = null)
        {
            DataWriter writer;
            lock (_sync) writer = expected == null || _socket == expected ? _writer : null;
            if (writer == null) return false;
            await _write.WaitAsync();
            try
            {
                writer.WriteString(message.ToString(Formatting.None));
                await writer.StoreAsync();
                return true;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("relay-send-failed hresult=" + ex.HResult.ToString("X8"));
                return false;
            }
            finally { _write.Release(); }
        }

        // ------------------------------------------------------------ files

        private const int FileChunkBytes = 192 * 1024;
        private int _nextFileId;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<bool>> _fileAcks
            = new System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<bool>>();

        // Features the connected relay announced ("logs": Relay 1.0.2 keeps
        // log files apart from screenshots). Older relays announce none.
        private string[] _relayFeatures = new string[0];
        internal bool RelayHas(string feature) { lock (_sync) return Array.IndexOf(_relayFeatures, feature) >= 0; }

        private void ReadFeatures(JObject m)
        {
            var list = (m["features"] as JArray)?.Select(item => item.ToString()).Where(item => item.Length > 0 && item.Length <= 32).Take(16).ToArray();
            lock (_sync) _relayFeatures = list ?? new string[0];
        }

        // Sends a screenshot (kind null) or a log bundle (kind "log") to the relay,
        // which keeps it in its 截图 / 日志 page.
        // Returns null on success, otherwise a message for the user.
        internal async Task<string> SendFileAsync(Windows.Storage.StorageFile file, string title, string kind = null)
        {
            if (!Online) return IsPaired ? OfflineMessage : NotPairedMessage;
            byte[] bytes;
            try
            {
                var buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
                bytes = new byte[buffer.Length];
                using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(bytes);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return (kind == "log" ? "日志" : "截图") + "读取失败（" + ex.HResult.ToString("X8") + "）"; }
            int id = Interlocked.Increment(ref _nextFileId);
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _fileAcks[id] = ack;
            try
            {
                var begin = new JObject
                {
                    ["t"] = "file_begin", ["id"] = id, ["name"] = file.Name, ["mime"] = kind == "log" ? "application/zip" : file.ContentType ?? "image/png", ["size"] = bytes.Length,
                    ["title"] = title ?? "", ["taken"] = file.DateCreated.ToUnixTimeMilliseconds()
                };
                if (kind != null) begin["kind"] = kind;
                bool ok = await SendAsync(begin);
                for (int offset = 0; ok && offset < bytes.Length; offset += FileChunkBytes)
                    ok = await SendAsync(new JObject { ["t"] = "file_chunk", ["id"] = id, ["data"] = Convert.ToBase64String(bytes, offset, Math.Min(FileChunkBytes, bytes.Length - offset)) });
                ok = ok && await SendAsync(new JObject { ["t"] = "file_end", ["id"] = id });
                if (!ok) return "传输中断，请重试。";
                if (await Task.WhenAny(ack.Task, Task.Delay(20000)) != ack.Task) return RelayDeviceWord + "没有确认收到，请在 DanmuDeck Relay 里查看。";
                PlaybackDiagnosticsLog.Record("relay-file-sent bytes=" + bytes.Length + " ok=" + ack.Task.Result);
                return ack.Task.Result ? null : RelayDeviceWord + "保存失败，请检查存储空间。";
            }
            finally { _fileAcks.TryRemove(id, out _); }
        }

        internal const string NotPairedMessage = "需要先在安卓手机或 Windows 电脑上安装 DanmuDeck Relay，并在 设置 > DanmuDeck Relay 投屏 与这台设备配对。";
        internal static string OfflineMessage => RelayDeviceWord + "上的 DanmuDeck Relay 不在线：请在" + RelayDeviceWord + "上打开它，并连接到同一局域网。";

        // The link that is running now (screens outside MainPage use it to send files).
        internal static RelayLink Current { get; private set; }

        private void OnMessage(MessageWebSocket sender, MessageWebSocketMessageReceivedEventArgs args)
        {
            JObject message;
            try
            {
                message = JObject.Parse(ReadUtf8(args.GetDataReader()));
            }
            catch (Exception) { Close("read-failed", true, sender); return; }
            if (sender != _socket) return;
            try { Handle(sender, message); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                string type = message["t"]?.ToString();
                PlaybackDiagnosticsLog.Record("relay-message-failed type=" + type + " error=" + ex.GetType().Name);
                if (type == "pair_proof")
                    Close("pair-failed", true, sender, "验证或保存配对失败（" + ex.HResult.ToString("X8") + "），请重新配对。");
            }
        }

        private void Handle(MessageWebSocket sender, JObject m)
        {
            string type = m.Value<string>("t") ?? "";
            bool skipPairing = false;
            lock (_sync)
            {
                if (_probe && _socket == sender && _state == LinkState.Hello)
                {
                    _probeReply = RelayProtocol.ClassifyHelloReply(type);
                    // A reconnect scan looks for the paired relay only: never
                    // pop a code for another relay that is waiting to pair.
                    skipPairing = _probeReconnectOnly && _probeReply == RelayProtocol.ScanReply.Pairing;
                }
            }
            if (skipPairing) { Close("scan-skip-pairing", false, sender, handshakeOnly: true); return; }
            switch (type)
            {
                case "pair_begin":
                {
                    string id = m.Value<string>("relayId");
                    string nonce = m.Value<string>("nonce") ?? "";
                    if (!RelayProtocol.IsPairingIdentity(_relayId, id) || nonce.Length < 16 || nonce.Length > 64)
                    {
                        Close("invalid-pair-begin", true, sender, "中转身份无效，请确认地址和中转版本。", handshakeOnly: true);
                        return;
                    }
                    string code;
                    lock (_sync)
                    {
                        if (_socket != sender || _state != LinkState.Hello) return;
                        _relayId = id;
                        _nonceR = nonce;
                        if (!string.IsNullOrWhiteSpace(m.Value<string>("relayName"))) _relayName = m.Value<string>("relayName");
                        _relayPlatform = m.Value<string>("relayPlatform") ?? "android";
                        _relayFeatures = (m["features"] as JArray)?.Select(item => item.ToString()).Where(item => item.Length > 0 && item.Length <= 32).Take(16).ToArray() ?? new string[0];
                        _code = code = RelayProtocol.PairingCode();
                        _failures = 0;
                        _state = LinkState.Pairing;
                        CompleteManualConnect(null);
                    }
                    PlaybackDiagnosticsLog.Record("relay-pairing-code-shown");
                    PairingCodeShown?.Invoke(code, RelayName);
                    break;
                }
                case "pair_proof":
                {
                    string code, nonceR, nonceD, relayId, relayName;
                    lock (_sync)
                    {
                        if (_socket != sender || _state != LinkState.Pairing || _code == null) return;
                        code = _code; nonceR = _nonceR; nonceD = _nonceD; relayId = _relayId; relayName = _relayName;
                    }
                    if (!RelayProtocol.Same(m.Value<string>("mac"), RelayProtocol.PairProof(code, nonceR, nonceD)))
                    {
                        int left;
                        lock (_sync) left = RelayProtocol.MaxPairAttempts - ++_failures;
                        Send(new JObject { ["t"] = "pair_fail", ["left"] = Math.Max(0, left) });
                        PlaybackDiagnosticsLog.Record("relay-pairing-wrong-code left=" + left);
                        if (left <= 0)
                        {
                            // The code is void; a fresh one appears on the next connection.
                            _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(2);
                            lock (_sync) _code = null;
                            Task.Delay(300).ContinueWith(_ => Close("pair-attempts", false, sender));
                        }
                        return;
                    }
                    var key = RelayProtocol.PairKey(code, nonceR, nonceD);
                    lock (_sync)
                    {
                        if (_socket != sender || _state != LinkState.Pairing || _code != code) return;
                        SaveKey(relayId, key);
                        SetSetting(PairedIdKey, relayId);
                        SetSetting(PairedNameKey, relayName);
                        SetSetting(PairedPlatformKey, _relayPlatform);
                        SetSetting(PairedAddressKey, _relayAddress);
                        _state = LinkState.Online;
                        _code = null;
                        _backoff = TimeSpan.FromSeconds(1);
                        ResetReconnectScan();
                    }
                    Send(new JObject { ["t"] = "paired", ["mac"] = RelayProtocol.DeviceMac(key, nonceR, nonceD) });
                    Send(new JObject { ["t"] = "focus", ["foreground"] = _foreground });
                    PlaybackDiagnosticsLog.Record("relay-paired");
                    PairingSucceeded?.Invoke(relayName);
                    StateChanged?.Invoke();
                    break;
                }
                case "pair_cancel":
                    Close("pair-cancel", false, sender);
                    _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(3);
                    break;
                case "challenge":
                {
                    string relayId, nonceD;
                    lock (_sync)
                    {
                        if (_socket != sender || _state != LinkState.Hello) return;
                        // The challenge contains no ID. Only the stored key can
                        // authenticate a known relay after its IP changes.
                        relayId = _relayId.Length == 0 ? PairedRelayId : _relayId;
                        nonceD = _nonceD;
                    }
                    string nonceR = m.Value<string>("nonce") ?? "";
                    var key = relayId.Length > 0 && relayId == PairedRelayId ? LoadKey(relayId) : null;
                    if (key == null || nonceR.Length < 16 || !RelayProtocol.Same(m.Value<string>("mac"), RelayProtocol.RelayMac(key, nonceD, nonceR)))
                    {
                        PlaybackDiagnosticsLog.Record("relay-challenge-rejected haveKey=" + (key != null));
                        Close("challenge-rejected", true, sender, "配对记录不匹配，请在中转端移除旧记录，再点「添加设备」。");
                        return;
                    }
                    lock (_sync)
                    {
                        if (_socket != sender || _state != LinkState.Hello) return;
                        _relayId = relayId;
                        _nonceR = nonceR;
                        _state = LinkState.Challenged;
                    }
                    Send(new JObject { ["t"] = "auth", ["mac"] = RelayProtocol.DeviceMac(key, nonceR, nonceD) });
                    break;
                }
                case "authed":
                    lock (_sync)
                    {
                        if (_socket != sender || _state != LinkState.Challenged) return;
                        _state = LinkState.Online;
                        _backoff = TimeSpan.FromSeconds(1);
                        ResetReconnectScan();
                        if (!string.IsNullOrWhiteSpace(m.Value<string>("relayName"))) _relayName = m.Value<string>("relayName");
                        SetSetting(PairedAddressKey, _relayAddress);
                        CompleteManualConnect(null);
                    }
                    SetSetting(PairedNameKey, RelayName);
                    ReadFeatures(m);
                    if (m.Value<string>("relayPlatform") is string platform && platform.Length > 0) SetSetting(PairedPlatformKey, platform);
                    PlaybackDiagnosticsLog.Record("relay-online address=" + RelayAddress);
                    Send(new JObject { ["t"] = "focus", ["foreground"] = _foreground });
                    StateChanged?.Invoke();
                    break;
                case "unpaired":
                {
                    bool removed;
                    lock (_sync)
                    {
                        if (_socket != sender) return;
                        // An idle relay, or an unrelated host at an old IP,
                        // must never erase the pairing before authentication.
                        removed = _state == LinkState.Online && _relayId == PairedRelayId;
                        if (removed) ForgetPairing();
                    }
                    _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(10);
                    Close("relay-unpaired", true, sender, removed ? null : "中转已响应，请先在中转端点「添加设备」再重试。");
                    break;
                }
                case "file_saved":
                {
                    TaskCompletionSource<bool> ack;
                    if (_fileAcks.TryGetValue(m.Value<int>("id"), out ack)) ack.TrySetResult(m.Value<bool?>("ok") ?? true);
                    break;
                }
                case "cmd":
                    if (Online) { var ignored = RunCommandAsync(m.Value<int>("id"), m.Value<string>("action") ?? "", m["params"] as JObject ?? new JObject()); }
                    break;
            }
        }

        private async Task RunCommandAsync(int id, string action, JObject parameters)
        {
            PlaybackDiagnosticsLog.Record("relay-command " + action + " #" + id);
            JObject result = null;
            bool ok = true;
            try { result = await _command(new CastCommand(action, parameters)); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                ok = false;
                PlaybackDiagnosticsLog.Record("relay-command-failed action=" + action + " error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8"));
            }
            Send(new JObject { ["t"] = "ack", ["id"] = id, ["ok"] = ok, ["result"] = result });
        }

        // ------------------------------------------------------------ timer

        private void OnTick(object state)
        {
            if (_disposed) return;
            ++_ticks;
            try
            {
                if (Online)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (now - _lastPing >= TimeSpan.FromSeconds(15)) { _lastPing = now; Send(new JObject { ["t"] = "ping" }); }
                    SendStatus();
                    return;
                }
                // Reconnect to the paired phone's last address even if its
                // multicast announcements are not reaching this device.
                MessageWebSocket expired;
                lock (_sync)
                    expired = (_state == LinkState.Hello || _state == LinkState.Challenged)
                        && DateTimeOffset.UtcNow >= _handshakeDeadline ? _socket : null;
                if (expired != null)
                {
                    Close("handshake-timeout", true, expired, "中转响应超时，请确认已打开「添加设备」。", handshakeOnly: true);
                    return;
                }
                if (_ticks % 5 != 0 || !Enabled || !IsPaired || Scanning) return;
                string address = LastPairedAddress;
                var at = DateTimeOffset.UtcNow;
                // The saved address failed twice (the relay's IP changed, or
                // it is off): look for the paired relay on the subnet, with a
                // growing gap so an absent relay costs one sweep in minutes.
                if ((address.Length == 0 || _reconnectMisses >= 2) && at >= _nextBackgroundScan)
                {
                    _nextBackgroundScan = at + _backgroundScanGap;
                    _backgroundScanGap = TimeSpan.FromMinutes(Math.Min(10, _backgroundScanGap.TotalMinutes * 2));
                    StartScan(TimeSpan.Zero, true);
                    return;
                }
                lock (_sync)
                {
                    if (_disposed || _state != LinkState.None || address.Length == 0 || at < _nextAttempt) return;
                    _state = LinkState.Hello;
                }
                ++_reconnectMisses;
                var ignored = ConnectAsync(address, RelayProtocol.RelayPort, PairedRelayId, PairedRelayName);
            }
            catch (Exception) { }
        }

        // Every second while something plays, otherwise when anything changes.
        private void SendStatus()
        {
            CastStatus status;
            try { status = _status() ?? new CastStatus { State = 7 }; }
            catch (Exception) { status = new CastStatus { State = 7 }; }
            var message = new JObject
            {
                ["t"] = "status", ["state"] = status.State, ["position"] = Math.Round(Math.Max(0, status.Position), 1),
                ["duration"] = Math.Round(Math.Max(0, double.IsNaN(status.Duration) ? 0 : status.Duration), 1), ["volume"] = status.Volume,
                ["speed"] = status.Speed.HasValue ? (JToken)status.Speed.Value : JValue.CreateNull(),
                ["danmaku"] = status.Danmaku.HasValue ? (JToken)status.Danmaku.Value : JValue.CreateNull(),
                ["quality"] = status.Quality ?? (JToken)JValue.CreateNull(), ["episode"] = status.Episode ?? (JToken)JValue.CreateNull()
            };
            string text = message.ToString(Formatting.None);
            bool active = status.State == 3 || status.State == 4 || status.State == 5;
            if (!active && text == _lastStatus) return;
            _lastStatus = text;
            Send(message);
        }
    }
}
