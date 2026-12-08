using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace BiliXbox.Services
{
    // Bilibili flags some PGC episodes is_drm while serving plain MP4 files
    // without any PlayReady/Widevine data. Before giving up on such an episode,
    // read the head of each candidate track and look for the ISO BMFF boxes that
    // a CENC-encrypted file must carry. Only files proven clear are played; this
    // never decrypts or works around real protection.
    internal static class DrmMediaCheck
    {
        internal const int HeadBytes = 65536;
        internal static readonly string[] EncryptionBoxes = { "encv", "enca", "sinf", "schm", "tenc", "pssh", "senc" };
        internal static TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(20);

        // fetch(uri, token) returns the HTTP status and the first HeadBytes bytes of the resource.
        internal static async Task<Tuple<bool, string>> RunAsync(JToken data,
            Func<Uri, CancellationToken, Task<Tuple<int, byte[]>>> fetch, CancellationToken ct)
        {
            if (fetch == null) return Tuple.Create(false, "drm-media skipped=no-fetch");
            var dash = data?["dash"] as JObject;
            var videos = (dash?["video"] as JArray ?? new JArray()).Where(track => track is JObject).ToList();
            if (videos.Count == 0)
            {
                // Previews of paid films often come as one progressive file (durl).
                var segments = (data?["durl"] as JArray ?? new JArray()).Where(segment => segment is JObject).Take(3).ToList();
                if (segments.Count == 0) return Tuple.Create(false, "drm-media skipped=no-media");
                var checks = await Task.WhenAll(segments.Select(segment => CheckTrackAsync("durl", segment, fetch, ct)));
                return Tuple.Create(checks.All(result => result.Item1), "drm-media " + string.Join(" ", checks.Select(result => result.Item2)));
            }
            var candidates = new List<Tuple<string, JToken>>();
            // One video track per codec family is enough: the player only chooses among these.
            foreach (var track in videos.GroupBy(track => Str(track, "codecid")).Select(group => group.First()).Take(3))
                candidates.Add(Tuple.Create("video", track));
            var audio = (dash["audio"] as JArray)?.FirstOrDefault(track => track is JObject);
            if (audio == null) return Tuple.Create(false, "drm-media skipped=no-dash-audio");
            candidates.Add(Tuple.Create("audio", audio));
            var dolby = (dash["dolby"]?["audio"] as JArray)?.FirstOrDefault(track => track is JObject);
            if (dolby != null) candidates.Add(Tuple.Create("dolby", dolby));
            var flac = dash["flac"]?["audio"] as JObject;
            if (flac != null) candidates.Add(Tuple.Create("flac", (JToken)flac));
            var results = await Task.WhenAll(candidates.Select(item => CheckTrackAsync(item.Item1, item.Item2, fetch, ct)));
            return Tuple.Create(results.All(result => result.Item1),
                "drm-media " + string.Join(" ", results.Select(result => result.Item2)));
        }

        private static async Task<Tuple<bool, string>> CheckTrackAsync(string kind, JToken track,
            Func<Uri, CancellationToken, Task<Tuple<int, byte[]>>> fetch, CancellationToken ct)
        {
            string label = kind + "[" + Safe(Str(track, "codecs")) + "]=";
            string url = Str(track, "baseUrl");
            if (url.Length == 0) url = Str(track, "base_url");
            if (url.Length == 0) url = Str(track, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return Tuple.Create(false, label + "invalid-url");
            string failure = "";
            for (int attempt = 1; attempt <= 2; ++attempt)
            {
                try
                {
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeout.CancelAfter(AttemptTimeout);
                        var response = await fetch(uri, timeout.Token);
                        var bytes = response?.Item2 ?? new byte[0];
                        int status = response?.Item1 ?? 0;
                        var boxes = FindEncryptionBoxes(bytes);
                        bool mp4 = ContainsAscii(bytes, "ftyp") || ContainsAscii(bytes, "moov");
                        // FLV has no CENC encryption; its payload bytes are not box names.
                        bool flv = bytes.Length >= 3 && bytes[0] == (byte)'F' && bytes[1] == (byte)'L' && bytes[2] == (byte)'V';
                        if (flv) boxes = new string[0];
                        bool ok = status >= 200 && status < 300 && (mp4 || flv);
                        string detail = "(http=" + status.ToString(CultureInfo.InvariantCulture) + " bytes=" + bytes.Length.ToString(CultureInfo.InvariantCulture)
                            + (flv ? " flv=1" : "") + (attempt > 1 ? " retried=" + failure : "") + (boxes.Length > 0 ? " boxes=" + string.Join(",", boxes) : "") + ")";
                        if (!ok) return Tuple.Create(false, label + "unreadable" + detail);
                        return Tuple.Create(boxes.Length == 0, label + (boxes.Length == 0 ? "clear" : "encrypted") + detail);
                    }
                }
                catch (Exception error) when (!(error is OutOfMemoryException) && !ct.IsCancellationRequested)
                {
                    failure = error is OperationCanceledException ? "timeout" : error.GetType().Name;
                }
            }
            ct.ThrowIfCancellationRequested();
            return Tuple.Create(false, label + "failed(" + failure + " x2)");
        }

        internal static string[] FindEncryptionBoxes(byte[] bytes)
            => EncryptionBoxes.Where(box => ContainsAscii(bytes, box)).ToArray();

        private static bool ContainsAscii(byte[] bytes, string value)
        {
            if (bytes == null || bytes.Length < value.Length) return false;
            var pattern = Encoding.ASCII.GetBytes(value);
            for (int i = 0; i <= bytes.Length - pattern.Length; ++i)
            {
                int j = 0;
                while (j < pattern.Length && bytes[i + j] == pattern[j]) ++j;
                if (j == pattern.Length) return true;
            }
            return false;
        }

        private static string Str(JToken token, string name) => token is JObject item ? item[name]?.ToString() ?? "" : "";
        private static string Safe(string value) => System.Text.RegularExpressions.Regex.Replace(value ?? "", "[^A-Za-z0-9._-]", "");
    }
}
