using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Services;

namespace DanmuDeck.Relay
{
    // ws://<this PC>:9959/dd — the consoles connect out to the relay (retail Xbox
    // cannot accept inbound LAN connections), pair or authenticate, then receive
    // cast commands and report playback state. Same messages as relay/android.
    internal sealed class RelayServer
    {
        internal const int Port = 9959;
        private const string Path = "/dd";
        private const int MaxMessage = 4 * 1024 * 1024;
        private TcpListener _listener;
        private CancellationTokenSource _stop;

        internal void Start()
        {
            _stop = new CancellationTokenSource();
            try
            {
                _listener = new TcpListener(IPAddress.Any, Port);
                _listener.Start();
                RelayHub.Record("WebSocket 监听 " + Port);
            }
            catch (SocketException ex)
            {
                RelayHub.Failure = "端口 " + Port + " 无法监听（" + ex.SocketErrorCode + "）";
                RelayHub.Record(RelayHub.Failure);
                return;
            }
            _ = AcceptLoop(_stop.Token);
        }

        internal void Stop()
        {
            _stop?.Cancel();
            try { _listener?.Stop(); } catch (Exception) { }
            foreach (var p in RelayHub.Snapshot()) p.Close();
        }

        private async Task AcceptLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception) { return; }
                _ = Serve(client, token);
            }
        }

        private static async Task<string> ReadHead(Stream stream, CancellationToken token)
        {
            var buffer = new byte[1];
            var head = new StringBuilder();
            while (head.Length < 8192)
            {
                if (await stream.ReadAsync(buffer, 0, 1) == 0) return null;
                head.Append((char)buffer[0]);
                if (head.Length >= 4 && head[head.Length - 1] == '\n' && head[head.Length - 2] == '\r' && head[head.Length - 3] == '\n' && head[head.Length - 4] == '\r') return head.ToString();
            }
            return null;
        }

        private async Task Serve(TcpClient client, CancellationToken token)
        {
            Peer peer = null;
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    string head;
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        timeout.CancelAfter(8000);
                        head = await ReadHead(stream, timeout.Token);
                    }
                    if (head == null) return;
                    var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var first = lines[0].Split(' ');
                    string key = lines.Select(l => l.Split(new[] { ':' }, 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                        .Select(p => p[1].Trim()).FirstOrDefault();
                    if (first.Length < 3 || first[0] != "GET" || first[1].Split('?')[0] != Path || string.IsNullOrEmpty(key))
                    {
                        var notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(notFound, 0, notFound.Length, token);
                        return;
                    }
                    string accept = Convert.ToBase64String(Compat.Sha1(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    var upgrade = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
                    await stream.WriteAsync(upgrade, 0, upgrade.Length, token);
                    var socket = new RelayWebSocket(stream);
                    string address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";
                    peer = new Peer(socket, address);
                    RelayHub.Add(peer);
                    RelayHub.Record("连接：" + address);
                    await ReceiveLoop(peer, token);
                }
                catch (Exception) { }
                finally
                {
                    if (peer != null)
                    {
                        RelayHub.Remove(peer);
                        Screenshots.AbortAll(peer);
                        RelayHub.Record("断开：" + (peer.Name.Length > 0 ? peer.Name : peer.Address));
                        if (peer.State == PeerState.Pairing) RelayHub.RaisePair(new PairEvent(PairEventKind.Candidates, RelayHub.PairingCandidates()));
                        RelayHub.Notify();
                    }
                }
            }
        }

        private async Task ReceiveLoop(Peer peer, CancellationToken token)
        {
            var buffer = new byte[64 * 1024];
            var message = new MemoryStream();
            while (peer.Socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var result = await peer.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (result.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessage) return;
                if (!result.EndOfMessage) continue;
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                if (result.MessageType != WebSocketMessageType.Text) continue;
                JsonObject m;
                try { m = JsonNode.Parse(text) as JsonObject; } catch (Exception) { continue; }
                if (m != null) Handle(peer, m);
            }
        }

        private static string Str(JsonObject m, string key, int max = 256)
        {
            string value;
            try { value = m[key]?.GetValue<string>() ?? ""; } catch (Exception) { value = m[key]?.ToString() ?? ""; }
            return value.Length > max ? value.Substring(0, max) : value;
        }

        private static int Int(JsonObject m, string key, int fallback = 0)
        {
            try { return m[key]?.GetValue<int>() ?? fallback; } catch (Exception) { return int.TryParse(m[key]?.ToString(), out int v) ? v : fallback; }
        }

        private static bool Bool(JsonObject m, string key, bool fallback)
        {
            try { return m[key]?.GetValue<bool>() ?? fallback; } catch (Exception) { return fallback; }
        }

        private void Handle(Peer peer, JsonObject m)
        {
            switch (Str(m, "t"))
            {
                case "hello": Hello(peer, m); break;
                case "auth": Auth(peer, m); break;
                case "paired": Paired(peer, m); break;
                case "pair_fail":
                    int left = Int(m, "left");
                    RelayHub.Record("配对码错误，剩余 " + left + " 次（" + peer.Name + "）");
                    RelayHub.RaisePair(new PairEvent(PairEventKind.Failed, left));
                    break;
                case "ping": peer.Send(new JsonObject { ["t"] = "pong" }); break;
                default: if (peer.State == PeerState.Online) Online(peer, m); break;
            }
        }

        private void Hello(Peer peer, JsonObject m)
        {
            peer.DeviceId = Str(m, "deviceId", 64);
            peer.Platform = Str(m, "platform", 16).ToLowerInvariant();
            peer.Name = Str(m, "name", 64);
            if (string.IsNullOrWhiteSpace(peer.Name)) peer.Name = peer.Platform;
            peer.AppVersion = Str(m, "appVersion", 32);
            peer.NonceD = Str(m, "nonce", 64);
            peer.NonceR = RelayProtocol.Nonce();
            if (peer.DeviceId.Length == 0 || peer.NonceD.Length < 16) { peer.Close(); return; }
            var pairing = Store.Pairing(peer.DeviceId);
            if (pairing != null)
            {
                peer.State = PeerState.Challenged;
                peer.Send(new JsonObject { ["t"] = "challenge", ["nonce"] = peer.NonceR, ["mac"] = RelayProtocol.RelayMac(pairing.Key, peer.NonceD, peer.NonceR) });
            }
            else if (RelayHub.PairingTarget != null && RelayHub.PairingTarget == peer.Platform)
            {
                peer.State = PeerState.Pairing;
                peer.Send(new JsonObject { ["t"] = "pair_begin", ["nonce"] = peer.NonceR, ["relayId"] = Store.RelayId, ["relayName"] = Store.ComputerName, ["relayPlatform"] = "windows", ["features"] = Features() });
                RelayHub.Record(peer.Name + " 正在显示配对码");
                RelayHub.RaisePair(new PairEvent(PairEventKind.Candidates, RelayHub.PairingCandidates()));
            }
            else
            {
                peer.Send(new JsonObject { ["t"] = "unpaired" });
                _ = CloseLater(peer);
            }
            RelayHub.Notify();
        }

        // "logs": log bundles are kept apart from screenshots (Relay 1.0.2).
        private static JsonArray Features() => new JsonArray("logs");

        private static async Task CloseLater(Peer peer) { await Task.Delay(300); peer.Close(); }

        private void Auth(Peer peer, JsonObject m)
        {
            if (peer.State != PeerState.Challenged) return;
            var pairing = Store.Pairing(peer.DeviceId);
            if (pairing == null || !RelayProtocol.Same(Str(m, "mac"), RelayProtocol.DeviceMac(pairing.Key, peer.NonceR, peer.NonceD)))
            {
                RelayHub.Record("认证失败：" + peer.Name);
                peer.Close();
                return;
            }
            // Another connection of the same console is stale.
            foreach (var other in RelayHub.Snapshot()) if (other != peer && other.DeviceId == peer.DeviceId) other.Close();
            peer.State = PeerState.Online;
            if (pairing.Name != peer.Name) Store.Rename(peer.DeviceId, peer.Name);
            peer.Send(new JsonObject { ["t"] = "authed", ["relayName"] = Store.ComputerName, ["relayPlatform"] = "windows", ["features"] = Features() });
            RelayHub.Record(peer.Name + " 已上线");
            RelayHub.Notify();
        }

        private void Paired(Peer peer, JsonObject m)
        {
            string code = peer.PendingCode;
            if (peer.State != PeerState.Pairing || code == null) return;
            byte[] key = RelayProtocol.PairKey(code, peer.NonceR, peer.NonceD);
            // The console proves it derived the same key.
            if (!RelayProtocol.Same(Str(m, "mac"), RelayProtocol.DeviceMac(key, peer.NonceR, peer.NonceD))) { peer.Close(); return; }
            Store.SavePairing(new Pairing(peer.DeviceId, peer.Name, peer.Platform, key, Compat.UnixMillisecondsNow()));
            peer.State = PeerState.Online;
            Interlocked.Exchange(ref peer.ForegroundAt, Compat.TickCount64);
            RelayHub.Record("配对成功：" + peer.Name);
            RelayHub.EndPairing();
            RelayHub.RaisePair(new PairEvent(PairEventKind.Succeeded, 0, peer.Name));
            RelayHub.Notify();
        }

        private void Online(Peer peer, JsonObject m)
        {
            switch (Str(m, "t"))
            {
                case "ack": RelayHub.Ack(Int(m, "id"), Bool(m, "ok", true), m["result"] as JsonObject); break;
                case "status": peer.Status = m; break;
                case "file_begin":
                    if (!Screenshots.Begin(peer, m)) peer.Send(new JsonObject { ["t"] = "file_saved", ["id"] = Int(m, "id"), ["ok"] = false });
                    break;
                case "file_chunk": Screenshots.Chunk(peer, m); break;
                case "file_end":
                    var shot = Screenshots.End(peer, m);
                    peer.Send(new JsonObject { ["t"] = "file_saved", ["id"] = Int(m, "id"), ["ok"] = shot != null });
                    if (shot != null && shot.IsLog)
                    {
                        RelayHub.Record("收到日志：" + System.IO.Path.GetFileName(shot.Path) + "（" + peer.Name + "）");
                        RelayHub.RaiseLog(shot);
                    }
                    else if (shot != null)
                    {
                        RelayHub.Record("收到截图：" + System.IO.Path.GetFileName(shot.Path) + "（" + peer.Name + "）");
                        RelayHub.RaiseScreenshot(shot);
                    }
                    break;
                case "focus":
                    if (Bool(m, "foreground", false)) Interlocked.Exchange(ref peer.ForegroundAt, Compat.TickCount64);
                    RelayHub.Notify();
                    break;
            }
        }

    }
}
