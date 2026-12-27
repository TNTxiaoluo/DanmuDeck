using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Services;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.UI.Xaml.Controls;
using Windows.Web.Http;

namespace BiliXbox.Controls
{
    // Live CDN choice, live-edge catch-up and volume.
    public sealed partial class LiveHubView
    {
        private const string LiveVolumeKey = "liveVolume", LiveMutedKey = "liveMuted";
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2.5);
        private static readonly TimeSpan EdgeCheckInterval = TimeSpan.FromSeconds(5);
        private const double MaximumEdgeLagSeconds = 20, EdgeTargetSeconds = 6;

        // Hosts that froze or failed in this room; tried last until all have failed.
        private readonly HashSet<string> _failedLiveHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _currentLiveHost = "", _preferredLiveHost = "";
        private IReadOnlyList<string> _liveHosts = Array.Empty<string>();
        private readonly Stopwatch _edgeClock = new Stopwatch();
        private double _liveVolume = -1;
        private bool _liveMuted;

        internal static string HostOf(string address)
        {
            Uri uri;
            return Uri.TryCreate(address, UriKind.Absolute, out uri) ? uri.Host : "";
        }

        // mcdn / PCDN hosts are peer edge nodes; they are often slower and
        // less stable than the regular cn-* CDN, so keep them as backups.
        internal static bool IsPeerHost(string host)
            => host.IndexOf(".mcdn.", StringComparison.OrdinalIgnoreCase) >= 0 || host.IndexOf("pcdn", StringComparison.OrdinalIgnoreCase) >= 0
                || host.IndexOf("szbdyd", StringComparison.OrdinalIgnoreCase) >= 0;

        // Order: viewer's manual choice, healthy regular CDN, healthy peer
        // CDN, then failed hosts; probe latency breaks ties inside a group.
        internal static List<string> OrderLiveCandidates(IReadOnlyList<string> candidates, ISet<string> failed,
            string preferred, IDictionary<string, double> latency)
        {
            return candidates.Select((address, index) => new { address, index, host = HostOf(address) })
                .OrderBy(item => !string.IsNullOrEmpty(preferred) && string.Equals(item.host, preferred, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(item => failed != null && failed.Contains(item.host) ? 1 : 0)
                .ThenBy(item => latency != null && latency.ContainsKey(item.address) ? 0 : 1)
                .ThenBy(item => IsPeerHost(item.host) ? 1 : 0)
                .ThenBy(item => latency != null && latency.ContainsKey(item.address) ? latency[item.address] : double.MaxValue)
                .ThenBy(item => item.index)
                .Select(item => item.address).ToList();
        }

        private async Task<List<string>> RankLiveCandidatesAsync(IReadOnlyList<string> candidates, long roomId, CancellationToken token)
        {
            if (failedAll(candidates)) _failedLiveHosts.Clear();
            _liveHosts = candidates.Select(HostOf).Where(host => host.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var latency = new Dictionary<string, double>();
            if (candidates.Count > 1)
            {
                using (var probe = CancellationTokenSource.CreateLinkedTokenSource(token))
                using (var http = new HttpClient())
                {
                    http.DefaultRequestHeaders.Referer = new Uri("https://live.bilibili.com/" + roomId);
                    http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", BilibiliClient.UserAgent);
                    probe.CancelAfter(ProbeTimeout);
                    var probes = candidates.Take(8).Select(address => ProbeAsync(http, address, probe.Token)).ToList();
                    try { await Task.WhenAll(probes); } catch (Exception) { /* Each probe reports its own result. */ }
                    foreach (var result in probes.Where(task => task.Status == TaskStatus.RanToCompletion && task.Result.Item2 >= 0))
                        latency[result.Result.Item1] = result.Result.Item2;
                }
                token.ThrowIfCancellationRequested();
            }
            var ordered = OrderLiveCandidates(candidates, _failedLiveHosts, _preferredLiveHost, latency);
            RecordLive("cdn-ranked " + string.Join(",", ordered.Select(address =>
            {
                string host = HostOf(address); double ms;
                return host + ":" + (latency.TryGetValue(address, out ms) ? ms.ToString("0", CultureInfo.InvariantCulture) : "x")
                    + (_failedLiveHosts.Contains(host) ? "!" : "");
            })));
            return ordered;

            bool failedAll(IReadOnlyList<string> list) => list.Count > 0 && list.All(address => _failedLiveHosts.Contains(HostOf(address)));
        }

        private static async Task<Tuple<string, double>> ProbeAsync(HttpClient http, string address, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                using (var response = await http.GetAsync(new Uri(address)).AsTask(token))
                {
                    if (!response.IsSuccessStatusCode) return Tuple.Create(address, -1.0);
                    string body = await response.Content.ReadAsStringAsync().AsTask(token);
                    return Tuple.Create(address, body.Contains("#EXT") ? clock.Elapsed.TotalMilliseconds : -1.0);
                }
            }
            catch (Exception) { return Tuple.Create(address, -1.0); }
        }

        private void MarkLiveHostFailed(string reason)
        {
            if (reason == "expiry" || string.IsNullOrEmpty(_currentLiveHost)) return;
            _failedLiveHosts.Add(_currentLiveHost);
            if (string.Equals(_preferredLiveHost, _currentLiveHost, StringComparison.OrdinalIgnoreCase)) _preferredLiveHost = "";
        }

        private void ResetLiveRoute()
        {
            _failedLiveHosts.Clear(); _currentLiveHost = ""; _preferredLiveHost = ""; _liveHosts = Array.Empty<string>();
            _edgeClock.Reset();
        }

        // HLS live keeps playing from wherever it resumed after a stall. Each
        // stall adds delay until the playlist window moves past the player and
        // it stalls again. Jump back near the live edge when it lags too far.
        private void KeepNearLiveEdge(bool playing)
        {
            if (!playing || _player == null) { _edgeClock.Reset(); return; }
            if (!_edgeClock.IsRunning) { _edgeClock.Start(); return; }
            if (_edgeClock.Elapsed < EdgeCheckInterval) return;
            _edgeClock.Restart();
            try
            {
                var session = _player.PlaybackSession;
                if (!session.CanSeek) return;
                var ranges = session.GetSeekableRanges();
                if (ranges == null || ranges.Count == 0) return;
                var end = ranges[ranges.Count - 1].End;
                // A live stream whose end is unknown reports TimeSpan.MaxValue;
                // there is no real edge to seek to in that case.
                if (end <= TimeSpan.Zero || end.TotalSeconds > 6 * 3600) return;
                double lag = (end - session.Position).TotalSeconds;
                if (double.IsNaN(lag) || double.IsInfinity(lag) || lag <= MaximumEdgeLagSeconds) return;
                var target = end - TimeSpan.FromSeconds(EdgeTargetSeconds);
                if (target <= TimeSpan.Zero) return;
                RecordLive("edge-catch-up lagSec=" + lag.ToString("0.0", CultureInfo.InvariantCulture));
                session.Position = target;
            }
            catch (Exception ex) { RecordLive("edge-check-failed", ex); }
        }

        private void LoadLiveVolume()
        {
            if (_liveVolume >= 0) return;
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                var saved = values[LiveVolumeKey] as double? ?? values["playerVolume"] as double?;
                _liveVolume = saved.HasValue && !double.IsNaN(saved.Value) && !double.IsInfinity(saved.Value) ? Math.Max(0, Math.Min(1, saved.Value)) : 1;
                _liveMuted = values[LiveMutedKey] as bool? == true;
            }
            catch (Exception) { _liveVolume = 1; }
        }

        private void ApplyLiveVolume(MediaPlayer player)
        {
            LoadLiveVolume();
            // With a 7.1 audio sidecar playing, the picture player stays muted
            // and the sidecar carries the saved live volume.
            bool sidecar = _liveAudio != null;
            if (player != null)
            {
                try { player.Volume = _liveVolume; player.IsMuted = _liveMuted || (sidecar && !ReferenceEquals(player, _liveAudio)); }
                catch (Exception ex) { RecordLive("volume-failed", ex); }
            }
            var audio = _liveAudio;
            if (audio != null)
            {
                try { audio.Volume = _liveVolume; audio.IsMuted = _liveMuted; }
                catch (Exception ex) { RecordLive("volume-failed", ex); }
            }
            if (_volumeButton != null) _volumeButton.Content = VolumeLabel();
        }

        private string VolumeLabel() => "音量 " + (_liveMuted ? "静音" : Math.Round(_liveVolume * 100).ToString(CultureInfo.InvariantCulture) + "%");

        private void ChangeLiveVolume(double delta, bool toggleMute = false)
        {
            LoadLiveVolume();
            if (toggleMute) _liveMuted = !_liveMuted;
            else { _liveVolume = Math.Max(0, Math.Min(1, Math.Round((_liveVolume + delta) * 20) / 20)); _liveMuted = false; }
            ApplyLiveVolume(_player);
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                values[LiveVolumeKey] = _liveVolume; values[LiveMutedKey] = _liveMuted;
            }
            catch (Exception) { /* The new volume still applies for this session. */ }
            if (_pane == Pane.Volume) RenderVolumeRows();
        }

        private Button _volumeDown, _volumeUp, _volumeMute;

        private void RenderVolumePane()
        {
            LoadLiveVolume();
            _drawerNotice.Text = "直播音量单独保存，不影响视频音量。";
            _volumeUp = Row("", () => ChangeLiveVolume(0.1), "LiveVolumeUpButton");
            _volumeDown = Row("", () => ChangeLiveVolume(-0.1), "LiveVolumeDownButton");
            _volumeMute = Row("", () => ChangeLiveVolume(0, true), "LiveVolumeMuteButton");
            RenderVolumeRows();
            FocusFirstRow();
        }

        // Update labels in place so focus stays on the pressed row.
        private void RenderVolumeRows()
        {
            string current = VolumeLabel();
            SetRowText(_volumeUp, "音量 + 10%（当前 " + current.Substring(3) + "）");
            SetRowText(_volumeDown, "音量 − 10%");
            SetRowText(_volumeMute, _liveMuted ? "取消静音" : "静音");
            if (_volumeUp != null) _volumeUp.IsEnabled = _liveMuted || _liveVolume < 1;
            if (_volumeDown != null) _volumeDown.IsEnabled = !_liveMuted && _liveVolume > 0;
        }

        private static void SetRowText(Button row, string text)
        {
            if (row?.Content is TextBlock block) block.Text = text;
        }

        private void RenderRouteRows()
        {
            if (_liveHosts.Count <= 1) return;
            Row((string.IsNullOrEmpty(_preferredLiveHost) ? "✓  " : "") + "线路：自动（测速选择）", () => ChooseLiveRoute(""), "LiveRouteAuto");
            for (int index = 0; index < _liveHosts.Count; ++index)
            {
                string host = _liveHosts[index];
                string label = "线路 " + (index + 1) + (IsPeerHost(host) ? " · P2P 节点" : "") + (string.Equals(host, _currentLiveHost, StringComparison.OrdinalIgnoreCase) ? " · 使用中" : "")
                    + (_failedLiveHosts.Contains(host) ? " · 曾卡住" : "");
                Row((string.Equals(host, _preferredLiveHost, StringComparison.OrdinalIgnoreCase) ? "✓  " : "") + label, () => ChooseLiveRoute(host), "LiveRoute" + index);
            }
        }

        private void ChooseLiveRoute(string host)
        {
            _preferredLiveHost = host ?? "";
            if (!string.IsNullOrEmpty(host)) _failedLiveHosts.Remove(host);
            Run(() => ChangeQualityAsync(_playback?.QualityId ?? 10000, _playback?.IsHdr == true));
        }
    }
}
