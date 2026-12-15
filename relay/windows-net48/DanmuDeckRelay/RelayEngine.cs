using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DanmuDeck.Relay
{
    // Runs the WebSocket server, the 「我的小电视」 receiver and the discovery announcements.
    internal sealed class RelayEngine : IDisposable
    {
        private readonly RelayServer _server = new RelayServer();
        private readonly NvaReceiver _receiver = new NvaReceiver();
        private Timer _announcer;
        private UdpClient _announce;
        private string _announceIp;

        internal void Start()
        {
            RelayHub.Failure = null;
            RelayHub.OnlineChanged += _receiver.SetAdvertising;
            _receiver.Start();
            _server.Start();
            _announcer = new Timer(_ => Announce(), null, 0, 3000);
            RelayHub.Record("服务已启动 " + (RelayHub.LocalIp ?? "（未连接局域网）"));
            RelayHub.Notify();
        }

        public void Dispose()
        {
            RelayHub.OnlineChanged -= _receiver.SetAdvertising;
            _announcer?.Dispose();
            try { _announce?.Dispose(); } catch (Exception) { }
            _server.Stop();
            _receiver.Stop();
            RelayHub.Record("服务已停止");
        }

        // NOTIFY to the SSDP group every 3 s: consoles only listen to multicast
        // (retail Xbox drops inbound unicast), then connect out to the WebSocket.
        private void Announce()
        {
            try
            {
                string ip = NvaReceiver.LocalIp();
                if (ip == null) return;
                RelayHub.LocalIp = ip;
                if (_announce == null || ip != _announceIp)
                {
                    try { _announce?.Dispose(); } catch (Exception) { }
                    var udp = new UdpClient(new IPEndPoint(IPAddress.Parse(ip), 0));
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                    _announce = udp;
                    _announceIp = ip;
                }
                string target = RelayHub.PairingTarget;
                string text = Notify(Store.RelayId, Store.ComputerName, RelayServer.Port, target ?? "any", target != null);
                var bytes = Encoding.UTF8.GetBytes(text);
                _announce.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
            }
            catch (Exception)
            {
                try { _announce?.Dispose(); } catch (Exception) { }
                _announce = null;
            }
        }

        internal static string Notify(string id, string name, int port, string target, bool pairing)
        {
            string safe = name.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (safe.Length > 64) safe = safe.Substring(0, 64);
            return "NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nCACHE-CONTROL: max-age=10\r\nNT: urn:danmudeck:relay:1\r\nNTS: ssdp:alive\r\n" +
                "USN: uuid:" + id + "::urn:danmudeck:relay:1\r\nX-DD-ID: " + id + "\r\nX-DD-NAME: " + safe + "\r\nX-DD-PORT: " + port + "\r\n" +
                "X-DD-TARGET: " + target + "\r\nX-DD-PAIRING: " + (pairing ? 1 : 0) + "\r\n\r\n";
        }
    }
}
