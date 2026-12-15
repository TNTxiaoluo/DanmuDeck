using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Services;

namespace DanmuDeck.Relay.Tests
{
    // dotnet run -c Release   (stop DanmuDeck Relay first: the ports are the same)
    internal static class Program
    {
        private static int _failed, _passed;

        private static void Check(bool ok, string what)
        {
            if (ok) { ++_passed; Console.WriteLine("PASS  " + what); }
            else { ++_failed; Console.WriteLine("FAIL  " + what); }
        }

        // A fake 弹幕舱 console speaking the relay protocol.
        private sealed class FakeConsole : IDisposable
        {
            private readonly ClientWebSocket _ws = new ClientWebSocket();
            private readonly BlockingCollection<JsonObject> _inbox = new BlockingCollection<JsonObject>();
            internal readonly string DeviceId, Nonce = RelayProtocol.Nonce();
            internal byte[] Key;
            internal bool AnswerCommands = true;

            internal FakeConsole(string deviceId) { DeviceId = deviceId; }

            internal async Task ConnectAsync()
            {
                await _ws.ConnectAsync(new Uri("ws://127.0.0.1:" + RelayServer.Port + "/dd"), CancellationToken.None);
                _ = Task.Run(ReceiveLoop);
            }

            private async Task ReceiveLoop()
            {
                var buffer = new byte[1 << 20];
                try
                {
                    while (_ws.State == WebSocketState.Open)
                    {
                        var stream = new MemoryStream();
                        WebSocketReceiveResult r;
                        do { r = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None); stream.Write(buffer, 0, r.Count); } while (!r.EndOfMessage);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        var m = JsonNode.Parse(stream.ToArray()) as JsonObject;
                        if ((string)m["t"] == "cmd" && AnswerCommands)
                            await SendAsync(new JsonObject { ["t"] = "ack", ["id"] = (int)m["id"], ["ok"] = true, ["result"] = new JsonObject { ["currSpeed"] = 1.5 } });
                        _inbox.Add(m);
                    }
                }
                catch (Exception) { }
                _inbox.Add(new JsonObject { ["t"] = "_closed" });
            }

            internal Task SendAsync(JsonObject m) => _ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(m.ToJsonString())), WebSocketMessageType.Text, true, CancellationToken.None);

            internal JsonObject Next(string type, int ms = 5000)
            {
                var until = DateTime.UtcNow.AddMilliseconds(ms);
                while (DateTime.UtcNow < until)
                    if (_inbox.TryTake(out var m, 100) && ((string)m["t"] == type || (string)m["t"] == "_closed")) return (string)m["t"] == type ? m : null;
                return null;
            }

            internal Task HelloAsync() => SendAsync(new JsonObject { ["t"] = "hello", ["deviceId"] = DeviceId, ["platform"] = "xbox", ["name"] = "测试 Xbox", ["appVersion"] = "test", ["nonce"] = Nonce });

            public void Dispose() { try { _ws.Abort(); } catch (Exception) { } }
        }

        private static async Task<string> HttpAsync(string request)
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", NvaReceiver.HttpPort);
            var stream = client.GetStream();
            var payload = Encoding.UTF8.GetBytes(request);
            await stream.WriteAsync(payload, 0, payload.Length);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        // net48 Stream.WriteAsync has no single-argument overload.
        private static Task WriteAllAsync(Stream stream, byte[] bytes)
        {
            return stream.WriteAsync(bytes, 0, bytes.Length);
        }

        private static byte[] NvaCommand(uint counter, string method, string json)
        {
            var b = new System.Collections.Generic.List<byte> { 0xE0, (byte)(json == null ? 2 : 3), (byte)(counter >> 24), (byte)(counter >> 16), (byte)(counter >> 8), (byte)counter, 1, 7 };
            b.AddRange(Encoding.ASCII.GetBytes("Command"));
            b.Add((byte)method.Length); b.AddRange(Encoding.ASCII.GetBytes(method));
            if (json != null) { var j = Encoding.UTF8.GetBytes(json); b.AddRange(new[] { (byte)(j.Length >> 24), (byte)(j.Length >> 16), (byte)(j.Length >> 8), (byte)j.Length }); b.AddRange(j); }
            return b.ToArray();
        }

        private static async Task<int> Main()
        {
            string home = Path.Combine(Path.GetTempPath(), "DanmuDeckRelayTest-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("DANMUDECK_RELAY_HOME", home);
            var events = new BlockingCollection<PairEvent>();
            RelayHub.PairEventRaised += events.Add;
            bool? advertising = null;
            RelayHub.OnlineChanged += on => advertising = on;
            using var engine = new RelayEngine();
            engine.Start();
            Check(RelayHub.Failure == null, "ports 9956 / 9959 / udp 1900 open (" + (RelayHub.Failure ?? "ok") + ")");
            await Task.Delay(300);

            // An unpaired console is turned away when nobody is pairing.
            using (var stranger = new FakeConsole("stranger"))
            {
                await stranger.ConnectAsync();
                await stranger.HelloAsync();
                Check(stranger.Next("unpaired") != null, "unpaired console is told 'unpaired'");
            }

            // Pairing.
            const string code = "482913";
            RelayHub.BeginPairing("xbox");
            var console = new FakeConsole("fake-xbox-1");
            await console.ConnectAsync();
            await console.HelloAsync();
            var begin = console.Next("pair_begin");
            Check(begin != null && (string)begin["relayId"] == Store.RelayId, "pair_begin with relayId");
            string nonceR = (string)begin?["nonce"];
            Check(events.TryTake(out var candidates, 3000) && candidates.Kind == PairEventKind.Candidates && candidates.Count == 1, "UI sees one candidate");
            RelayHub.SubmitCode(code);
            var proof = console.Next("pair_proof");
            Check(proof != null && (string)proof["mac"] == RelayProtocol.PairProof(code, nonceR, console.Nonce), "pair_proof matches HMAC(code)");
            console.Key = RelayProtocol.PairKey(code, nonceR, console.Nonce);
            await console.SendAsync(new JsonObject { ["t"] = "paired", ["mac"] = RelayProtocol.DeviceMac(console.Key, nonceR, console.Nonce) });
            PairEvent done = null;
            var until = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < until && (done == null || done.Kind != PairEventKind.Succeeded)) events.TryTake(out done, 200);
            Check(done?.Kind == PairEventKind.Succeeded, "pairing succeeded");
            Check(Store.Pairings().Count == 1 && Store.Pairings()[0].Key.SequenceEqual(console.Key), "pairing key stored (DPAPI round trip)");
            Check(RelayHub.PairingTarget == null && RelayHub.Target()?.DeviceId == "fake-xbox-1", "console online and targeted");
            Check(advertising == true, "starts advertising 我的小电视");

            await console.SendAsync(new JsonObject { ["t"] = "status", ["state"] = 4, ["position"] = 65, ["duration"] = 300, ["speed"] = 1.0, ["danmaku"] = true, ["volume"] = 60 });
            await Task.Delay(200);

            // DLNA description.
            string description = await HttpAsync("GET /description.xml HTTP/1.1\r\nHost: x\r\n\r\n");
            Check(description.Contains("<friendlyName>我的小电视</friendlyName>") && description.Contains("<X_brandName>Xbox</X_brandName>") && description.Contains("uuid:XY"), "description.xml");
            string position = await HttpAsync(Soap("AVTransport", "GetPositionInfo", ""));
            Check(position.Contains("<RelTime>00:01:05</RelTime>") && position.Contains("<TrackDuration>00:05:00</TrackDuration>"), "GetPositionInfo from console status");
            await HttpAsync(Soap("NirvanaControl", "SetSpeed", "<Speed>1.5</Speed>"));
            var speed = console.Next("cmd");
            Check(speed != null && (string)speed["action"] == "SwitchSpeed" && (double)speed["params"]["speed"] == 1.5, "SOAP SetSpeed → SwitchSpeed");

            // NVA session from a fake phone.
            using (var phone = new TcpClient())
            {
                await phone.ConnectAsync("127.0.0.1", NvaReceiver.HttpPort);
                var s = phone.GetStream();
                await WriteAllAsync(s, Encoding.ASCII.GetBytes("SETUP /projection NVA/1.0\r\nSession: test\r\n\r\n"));
                var head = new StringBuilder();
                while (!head.ToString().EndsWith("\r\n\r\n")) head.Append((char)s.ReadByte());
                Check(head.ToString().StartsWith("NVA/1.0 200 OK"), "NVA SETUP accepted");
                await WriteAllAsync(s, NvaCommand(1, "Play", "{\"aid\":170001,\"cid\":279786,\"title\":\"测试\"}"));
                var reply = new byte[6];
                int got = 0;
                while (got < 6) got += await s.ReadAsync(reply, got, 6 - got);
                Check(reply[0] == 0xC0 && reply[5] == 1, "NVA Play acknowledged to the phone");
                var play = console.Next("cmd");
                Check(play != null && (string)play["action"] == "Play" && (long)play["params"]["aid"] == 170001, "NVA Play forwarded to the console");
                await WriteAllAsync(s, NvaCommand(2, "Pause", null));
                var pause = console.Next("cmd");
                Check(pause != null && (string)pause["action"] == "Pause", "NVA Pause forwarded");
                await WriteAllAsync(s, NvaCommand(3, "Seek", "{\"seekTs\":120}"));
                var seek = console.Next("cmd");
                Check(seek != null && (string)seek["action"] == "Seek" && (long)seek["params"]["seekTs"] == 120, "NVA Seek forwarded");
            }

            // Screenshot transfer (3 chunks).
            var png = new byte[450_000];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(png);
            await console.SendAsync(new JsonObject { ["t"] = "file_begin", ["id"] = 7, ["name"] = "DanmuDeck_20261212_120000.png", ["mime"] = "image/png", ["size"] = png.Length, ["title"] = "测试截图" });
            for (int o = 0; o < png.Length; o += 196608)
                await console.SendAsync(new JsonObject { ["t"] = "file_chunk", ["id"] = 7, ["data"] = Convert.ToBase64String(png, o, Math.Min(196608, png.Length - o)) });
            await console.SendAsync(new JsonObject { ["t"] = "file_end", ["id"] = 7 });
            var saved = console.Next("file_saved");
            Check(saved != null && (bool)saved["ok"], "file_saved ok");
            var shots = Screenshots.List();
            Check(shots.Count == 1 && File.ReadAllBytes(shots[0].Path).SequenceEqual(png) && shots[0].Title == "测试截图" && shots[0].From == "测试 Xbox", "screenshot stored intact with title");
            string copy = Screenshots.SaveToPictures(shots[0]);
            Check(File.Exists(copy), "保存到图片 copies to " + copy);
            File.Delete(copy);
            if (!Directory.EnumerateFileSystemEntries(Screenshots.SavedFolder).Any()) Directory.Delete(Screenshots.SavedFolder);

            // Log bundle: kept apart from screenshots.
            var zip = new byte[20_000];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(zip);
            await console.SendAsync(new JsonObject { ["t"] = "file_begin", ["id"] = 8, ["kind"] = "log", ["name"] = "DanmuDeck_Log_20261215_120000.zip", ["mime"] = "application/zip", ["size"] = zip.Length, ["title"] = "弹幕舱日志" });
            await console.SendAsync(new JsonObject { ["t"] = "file_chunk", ["id"] = 8, ["data"] = Convert.ToBase64String(zip) });
            await console.SendAsync(new JsonObject { ["t"] = "file_end", ["id"] = 8 });
            var logSaved = console.Next("file_saved");
            Check(logSaved != null && (bool)logSaved["ok"], "log file_saved ok");
            string logPath = Path.Combine(Screenshots.LogFolder, "DanmuDeck_Log_20261215_120000.zip");
            Check(File.Exists(logPath) && File.ReadAllBytes(logPath).SequenceEqual(zip) && Screenshots.List().Count == 1, "log stored in Logs, not among screenshots");

            // Reconnect with the stored key.
            console.Dispose();
            await Task.Delay(300);
            var again = new FakeConsole("fake-xbox-1") { Key = console.Key };
            await again.ConnectAsync();
            await again.HelloAsync();
            var challenge = again.Next("challenge");
            string nonce2 = (string)challenge?["nonce"];
            Check(challenge != null && (string)challenge["mac"] == RelayProtocol.RelayMac(again.Key, again.Nonce, nonce2), "reconnect: relay proves the key");
            await again.SendAsync(new JsonObject { ["t"] = "auth", ["mac"] = RelayProtocol.DeviceMac(again.Key, nonce2, again.Nonce) });
            var authed = again.Next("authed");
            Check(authed != null && RelayHub.IsOnline("fake-xbox-1"), "reconnect: console authenticated");
            Check(authed?["features"] is JsonArray features && features.Any(item => (string)item == "logs"), "authed announces the logs feature");

            // A wrong code on a second console.
            RelayHub.BeginPairing("xbox");
            using (var second = new FakeConsole("fake-xbox-2"))
            {
                await second.ConnectAsync();
                await second.HelloAsync();
                second.Next("pair_begin");
                RelayHub.SubmitCode("000000");
                second.Next("pair_proof");
                await second.SendAsync(new JsonObject { ["t"] = "pair_fail", ["left"] = 4 });
                PairEvent failed = null;
                until = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < until && (failed == null || failed.Kind != PairEventKind.Failed)) events.TryTake(out failed, 200);
                Check(failed?.Kind == PairEventKind.Failed && failed.Count == 4, "wrong code reported with attempts left");
                RelayHub.EndPairing();
                Check(second.Next("pair_cancel") != null, "closing the pair window cancels the console's dialog");
            }

            // Unpair.
            RelayHub.Unpair("fake-xbox-1");
            Check(again.Next("unpaired") != null && Store.Pairings().Count == 0, "unpair tells the console and forgets the key");
            await Task.Delay(300);
            Check(advertising == false, "stops advertising with no console online");
            again.Dispose();

            engine.Dispose();
            try { Directory.Delete(home, true); } catch (Exception) { }
            Console.WriteLine(_failed == 0 ? "ALL " + _passed + " PASSED" : _failed + " FAILED, " + _passed + " passed");
            return _failed == 0 ? 0 : 1;
        }

        private static string Soap(string service, string action, string args)
        {
            string type = service == "NirvanaControl" ? "urn:app-bilibili-com:service:NirvanaControl:3" : "urn:schemas-upnp-org:service:" + service + ":1";
            string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:" + action + " xmlns:u=\"" + type + "\">" + args + "</u:" + action + "></s:Body></s:Envelope>";
            int length = Encoding.UTF8.GetByteCount(body);
            return "POST /" + service + "/action HTTP/1.1\r\nHost: x\r\nSOAPACTION: \"" + type + "#" + action + "\"\r\nContent-Length: " + length + "\r\n\r\n" + body;
        }
    }
}
