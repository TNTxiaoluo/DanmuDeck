using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Security.Credentials;
using Windows.Storage;
using Windows.Storage.Streams;

namespace BiliXbox.Services
{
    // Link to the DanmuDeck Relay Android app. A retail Xbox cannot accept
    // inbound LAN connections, so the phone hosts the 「我的小电视」 cast target
    // and this app connects out to it: the relay announces itself by SSDP
    // multicast (urn:danmudeck:relay:1), the console opens ws://<phone>:9959/dd,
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
        internal static bool Supported => Platform == "xbox";

        internal static string Platform
        {
            get
            {
                try { return Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Xbox" ? "xbox" : "windows"; }
                catch (Exception) { return "windows"; }
            }
        }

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
        private int _relayPort;
        private string _code;
        private int _failures;
        private bool _disposed;
        private volatile bool _foreground = true;
        private DateTimeOffset _nextAttempt = DateTimeOffset.MinValue, _pairCooldown = DateTimeOffset.MinValue, _lastPing;
        private TimeSpan _backoff = TimeSpan.FromSeconds(1);
        private string _lastStatus;
        private int _ticks;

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
        internal string Failure { get; private set; } = "";

        internal async Task StartAsync()
        {
            try
            {
                var ssdp = new DatagramSocket();
                // Share udp/1900 with CastReceiver and the system's SSDP listener.
                ssdp.Control.MulticastOnly = true;
                ssdp.MessageReceived += OnSsdpMessage;
                await ssdp.BindServiceNameAsync(SsdpPort);
                ssdp.JoinMulticastGroup(new HostName(SsdpAddress));
                _ssdp = ssdp;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                Failure = "局域网发现无法启动（" + ex.HResult.ToString("X8") + "）";
                PlaybackDiagnosticsLog.Record("relay-start-failed stage=ssdp hresult=" + ex.HResult.ToString("X8"));
            }
            _relayAddress = Setting(PairedAddressKey);
            _timer = new Timer(OnTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            Current = this;
            PlaybackDiagnosticsLog.Record("relay-listening ssdp=" + (_ssdp != null) + " paired=" + IsPaired + " platform=" + Platform);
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
                if (known && announcement.Address != Setting(PairedAddressKey)) SetSetting(PairedAddressKey, announcement.Address);
                lock (_sync)
                {
                    if (_state != LinkState.None) return;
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

        private async Task ConnectAsync(string address, int port, string relayId, string relayName)
        {
            var socket = new MessageWebSocket();
            socket.Control.MessageType = SocketMessageType.Utf8;
            socket.MessageReceived += OnMessage;
            socket.Closed += (s, e) => { if (s == _socket) Close("closed " + e.Code, true); };
            lock (_sync)
            {
                _socket = socket;
                _relayId = relayId;
                _relayName = relayName ?? "";
                _relayAddress = address;
                _relayPort = port;
                _nonceD = RelayProtocol.Nonce();
                _nonceR = "";
                _code = null;
                _failures = 0;
            }
            try
            {
                var connect = socket.ConnectAsync(new Uri("ws://" + address + ":" + port.ToString(CultureInfo.InvariantCulture) + "/dd")).AsTask();
                if (await Task.WhenAny(connect, Task.Delay(6000)) != connect) throw new TimeoutException();
                await connect;
                lock (_sync) { if (_socket != socket) return; _writer = new DataWriter(socket.OutputStream); }
                PlaybackDiagnosticsLog.Record("relay-connected address=" + address + " paired=" + (relayId == PairedRelayId));
                Send(new JObject
                {
                    ["t"] = "hello", ["deviceId"] = DeviceId, ["platform"] = Platform, ["name"] = DeviceName,
                    ["appVersion"] = AppVersionInfo.DisplayVersion, ["nonce"] = _nonceD
                });
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("relay-connect-failed address=" + address + " error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8"));
                if (_socket == socket) Close("connect-failed", true);
            }
        }

        private void Close(string reason, bool retry)
        {
            MessageWebSocket socket;
            DataWriter writer;
            bool wasOnline, wasPairing;
            lock (_sync)
            {
                socket = _socket; _socket = null;
                writer = _writer; _writer = null;
                wasOnline = _state == LinkState.Online;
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
            if (socket == null) return;
            if (retry && wasPairing) _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(5);
            try { writer?.DetachStream(); } catch (Exception) { }
            try { socket.Close(1000, "bye"); } catch (Exception) { }
            try { socket.Dispose(); } catch (Exception) { }
            PlaybackDiagnosticsLog.Record("relay-closed reason=" + reason);
            if (wasPairing) PairingClosed?.Invoke(reason == "pair-cancel" || reason == "pairing-cancelled" ? null
                : reason == "pair-attempts" ? "配对码错误次数过多，请在 DanmuDeck Relay 里重新开始配对。" : "与 DanmuDeck Relay 的连接已断开。");
            if (wasOnline) StateChanged?.Invoke();
        }

        private async void Send(JObject message) => await SendAsync(message);

        private async Task<bool> SendAsync(JObject message)
        {
            DataWriter writer;
            lock (_sync) writer = _writer;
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

        // Sends a screenshot to the phone, which keeps it in the relay app's 截图 page.
        // Returns null on success, otherwise a message for the user.
        internal async Task<string> SendFileAsync(Windows.Storage.StorageFile file, string title)
        {
            if (!Online) return IsPaired ? OfflineMessage : NotPairedMessage;
            byte[] bytes;
            try
            {
                var buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
                bytes = new byte[buffer.Length];
                using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(bytes);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return "截图读取失败（" + ex.HResult.ToString("X8") + "）"; }
            int id = Interlocked.Increment(ref _nextFileId);
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _fileAcks[id] = ack;
            try
            {
                bool ok = await SendAsync(new JObject
                {
                    ["t"] = "file_begin", ["id"] = id, ["name"] = file.Name, ["mime"] = file.ContentType ?? "image/png", ["size"] = bytes.Length,
                    ["title"] = title ?? "", ["taken"] = file.DateCreated.ToUnixTimeMilliseconds()
                });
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
            catch (Exception) { if (sender == _socket) Close("read-failed", true); return; }
            if (sender != _socket) return;
            try { Handle(message); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            { PlaybackDiagnosticsLog.Record("relay-message-failed type=" + message.Value<string>("t") + " error=" + ex.GetType().Name); }
        }

        private void Handle(JObject m)
        {
            string type = m.Value<string>("t") ?? "";
            switch (type)
            {
                case "pair_begin":
                {
                    string code;
                    lock (_sync)
                    {
                        if (_state != LinkState.Hello) return;
                        _nonceR = m.Value<string>("nonce") ?? "";
                        if (!string.IsNullOrWhiteSpace(m.Value<string>("relayName"))) _relayName = m.Value<string>("relayName");
                        _relayPlatform = m.Value<string>("relayPlatform") ?? "android";
                        _code = code = RelayProtocol.PairingCode();
                        _failures = 0;
                        _state = LinkState.Pairing;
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
                        if (_state != LinkState.Pairing || _code == null) return;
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
                            Task.Delay(300).ContinueWith(_ => Close("pair-attempts", false));
                        }
                        return;
                    }
                    var key = RelayProtocol.PairKey(code, nonceR, nonceD);
                    SaveKey(relayId, key);
                    SetSetting(PairedIdKey, relayId);
                    SetSetting(PairedNameKey, relayName);
                    lock (_sync) SetSetting(PairedPlatformKey, _relayPlatform);
                    SetSetting(PairedAddressKey, RelayAddress);
                    lock (_sync) { _state = LinkState.Online; _code = null; _backoff = TimeSpan.FromSeconds(1); }
                    Send(new JObject { ["t"] = "paired", ["mac"] = RelayProtocol.DeviceMac(key, nonceR, nonceD) });
                    Send(new JObject { ["t"] = "focus", ["foreground"] = _foreground });
                    PlaybackDiagnosticsLog.Record("relay-paired");
                    PairingSucceeded?.Invoke(relayName);
                    StateChanged?.Invoke();
                    break;
                }
                case "pair_cancel":
                    Close("pair-cancel", false);
                    _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(3);
                    break;
                case "challenge":
                {
                    string relayId, nonceD;
                    lock (_sync)
                    {
                        if (_state != LinkState.Hello) return;
                        relayId = _relayId; nonceD = _nonceD;
                    }
                    string nonceR = m.Value<string>("nonce") ?? "";
                    var key = LoadKey(relayId);
                    if (key == null || nonceR.Length < 16 || !RelayProtocol.Same(m.Value<string>("mac"), RelayProtocol.RelayMac(key, nonceD, nonceR)))
                    {
                        PlaybackDiagnosticsLog.Record("relay-challenge-rejected haveKey=" + (key != null));
                        Close("challenge-rejected", true);
                        return;
                    }
                    lock (_sync) { _nonceR = nonceR; _state = LinkState.Challenged; }
                    Send(new JObject { ["t"] = "auth", ["mac"] = RelayProtocol.DeviceMac(key, nonceR, nonceD) });
                    break;
                }
                case "authed":
                    lock (_sync)
                    {
                        if (_state != LinkState.Challenged) return;
                        _state = LinkState.Online;
                        _backoff = TimeSpan.FromSeconds(1);
                        if (!string.IsNullOrWhiteSpace(m.Value<string>("relayName"))) _relayName = m.Value<string>("relayName");
                    }
                    SetSetting(PairedNameKey, RelayName);
                    if (m.Value<string>("relayPlatform") is string platform && platform.Length > 0) SetSetting(PairedPlatformKey, platform);
                    PlaybackDiagnosticsLog.Record("relay-online address=" + RelayAddress);
                    Send(new JObject { ["t"] = "focus", ["foreground"] = _foreground });
                    StateChanged?.Invoke();
                    break;
                case "unpaired":
                {
                    string relayId;
                    lock (_sync) relayId = _relayId;
                    // The phone removed this console: forget its key.
                    if (relayId == PairedRelayId) ForgetPairing();
                    _pairCooldown = DateTimeOffset.UtcNow.AddSeconds(10);
                    Close("relay-unpaired", false);
                    StateChanged?.Invoke();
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
                string address = Setting(PairedAddressKey);
                bool idle;
                lock (_sync) idle = _state == LinkState.None;
                if (!idle || !Enabled || !IsPaired || address.Length == 0 || DateTimeOffset.UtcNow < _nextAttempt || _ticks % 5 != 0) return;
                lock (_sync) { if (_state != LinkState.None) return; _state = LinkState.Hello; }
                var ignored = ConnectAsync(address, 9959, PairedRelayId, PairedRelayName);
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
