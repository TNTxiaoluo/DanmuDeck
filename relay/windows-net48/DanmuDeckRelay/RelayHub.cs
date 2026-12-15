using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Services;

namespace DanmuDeck.Relay
{
    internal enum PeerState { Hello, Pairing, Challenged, Online }

    // One console connected to ws://<this PC>:9959/dd.
    internal sealed class Peer
    {
        private readonly SemaphoreSlim _send = new SemaphoreSlim(1, 1);
        internal Peer(WebSocket socket, string address) { Socket = socket; Address = address; }
        internal WebSocket Socket { get; }
        internal string Address { get; }
        internal volatile string DeviceId = "", Name = "", Platform = "", AppVersion = "", NonceD = "", NonceR = "";
        internal volatile PeerState State = PeerState.Hello;
        internal long ForegroundAt, ConnectedAt = Compat.TickCount64;
        internal volatile JsonObject Status;
        internal volatile string PendingCode;

        internal async void Send(JsonObject message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
            await _send.WaitAsync();
            try { if (Socket.State == WebSocketState.Open) await Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None); }
            catch (Exception) { }
            finally { _send.Release(); }
        }

        internal void Close()
        {
            try { Socket.Abort(); } catch (Exception) { }
        }
    }

    internal enum PairEventKind { Candidates, Failed, Succeeded }
    internal sealed record PairEvent(PairEventKind Kind, int Count = 0, string Name = "");

    // Shared state between the WebSocket server, the NVA receiver and the windows.
    internal static class RelayHub
    {
        private static readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> Pending = new ConcurrentDictionary<int, TaskCompletionSource<JsonObject>>();
        private static readonly LinkedList<string> Log = new LinkedList<string>();
        private static int _nextId;
        private static bool _lastOnline;

        internal static readonly List<Peer> Peers = new List<Peer>();
        internal static volatile string LocalIp;
        internal static volatile string Failure;
        internal static volatile string PairingTarget;

        internal static event Action Changed;
        internal static event Action<PairEvent> PairEventRaised;
        internal static event Action<Screenshots.Shot> ScreenshotReceived;
        // The NVA receiver advertises 我的小电视 only while a console is online.
        internal static event Action<bool> OnlineChanged;

        private static string LogPath => Path.Combine(Store.Folder, "relay.log");

        internal static Peer[] Snapshot() { lock (Peers) return Peers.ToArray(); }
        internal static void Add(Peer peer) { lock (Peers) Peers.Add(peer); }
        internal static void Remove(Peer peer) { lock (Peers) Peers.Remove(peer); }

        internal static void Notify()
        {
            bool online = OnlinePeers().Any();
            if (online != _lastOnline)
            {
                _lastOnline = online;
                OnlineChanged?.Invoke(online);
            }
            Changed?.Invoke();
        }

        internal static void RaisePair(PairEvent e) => PairEventRaised?.Invoke(e);

        internal static void RaiseScreenshot(Screenshots.Shot shot) { ScreenshotReceived?.Invoke(shot); Changed?.Invoke(); }
        internal static event Action<Screenshots.Shot> LogReceived;
        internal static void RaiseLog(Screenshots.Shot shot) { LogReceived?.Invoke(shot); Changed?.Invoke(); }

        internal static void Record(string text)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + text;
            lock (Log)
            {
                Log.AddLast(line);
                while (Log.Count > 60) Log.RemoveFirst();
                try
                {
                    Directory.CreateDirectory(Store.Folder);
                    var info = new FileInfo(LogPath);
                    if (info.Exists && info.Length > 512 * 1024) Compat.MoveOverwrite(LogPath, Path.Combine(Store.Folder, "relay.previous.log"));
                    File.AppendAllText(LogPath, DateTime.Now.ToString("MM-dd ") + line + Environment.NewLine);
                }
                catch (Exception) { }
            }
            Changed?.Invoke();
        }

        internal static List<string> Recent(int count) { lock (Log) return Log.Reverse().Take(count).ToList(); }

        internal static IEnumerable<Peer> OnlinePeers() => Snapshot().Where(p => p.State == PeerState.Online);

        internal static bool IsOnline(string deviceId) => OnlinePeers().Any(p => p.DeviceId == deviceId);

        // Commands go to the paired console that was most recently in the foreground.
        internal static Peer Target() => OnlinePeers().OrderByDescending(p => Interlocked.Read(ref p.ForegroundAt)).ThenByDescending(p => p.ConnectedAt).FirstOrDefault();

        internal static JsonObject Status() => Target()?.Status;

        internal static void BeginPairing(string target)
        {
            PairingTarget = target;
            Record("等待配对：" + target);
            Notify();
        }

        internal static void EndPairing()
        {
            if (PairingTarget == null) return;
            PairingTarget = null;
            foreach (var p in Snapshot().Where(p => p.State == PeerState.Pairing))
            {
                p.Send(new JsonObject { ["t"] = "pair_cancel" });
                _ = CloseSoon(p);
            }
            Notify();
        }

        private static async Task CloseSoon(Peer peer) { await Task.Delay(300); peer.Close(); }

        internal static int PairingCandidates() => Snapshot().Count(p => p.State == PeerState.Pairing);

        // The code typed here is checked by every waiting console; only the one showing it accepts.
        internal static int SubmitCode(string code)
        {
            var candidates = Snapshot().Where(p => p.State == PeerState.Pairing).ToList();
            foreach (var p in candidates)
            {
                p.PendingCode = code;
                p.Send(new JsonObject { ["t"] = "pair_proof", ["mac"] = RelayProtocol.PairProof(code, p.NonceR, p.NonceD) });
            }
            Record("已发送配对码到 " + candidates.Count + " 台设备");
            return candidates.Count;
        }

        internal static void Unpair(string deviceId)
        {
            Store.RemovePairing(deviceId);
            foreach (var p in Snapshot().Where(p => p.DeviceId == deviceId))
            {
                p.State = PeerState.Hello; // no longer a cast target
                p.Send(new JsonObject { ["t"] = "unpaired" });
                _ = CloseSoon(p);
            }
            Record("已取消配对：" + deviceId);
            Notify();
        }

        // The console's ack result (null on failure, timeout or with no console online).
        internal static Task<JsonObject> SendCommand(string action, JsonObject parameters)
        {
            var peer = Target();
            if (peer == null)
            {
                Record("指令 " + action + " 未发送：没有在线设备");
                return Task.FromResult<JsonObject>(null);
            }
            int id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            Pending[id] = tcs;
            peer.Send(new JsonObject { ["t"] = "cmd", ["id"] = id, ["action"] = action, ["params"] = Compat.Clone(parameters) ?? new JsonObject() });
            Record("指令 " + action + " → " + peer.Name);
            _ = Task.Delay(15000).ContinueWith(_ => { if (Pending.TryRemove(id, out var late)) late.TrySetResult(null); });
            return tcs.Task;
        }

        internal static void Ack(int id, bool ok, JsonObject result)
        {
            if (Pending.TryRemove(id, out var tcs)) tcs.TrySetResult(ok ? result ?? new JsonObject() : null);
        }
    }
}
