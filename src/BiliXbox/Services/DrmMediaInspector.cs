using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Windows.Web.Http;

namespace BiliXbox.Services
{
    // Test builds only. An episode flagged is_drm may still be served as plain
    // MP4. Read the first 64 KiB of the first video and audio track and look
    // for the ISO BMFF boxes a CENC-encrypted file must carry.
    internal static class DrmMediaInspector
    {
        private static readonly string[] EncryptionBoxes = { "encv", "enca", "sinf", "schm", "tenc", "pssh", "senc" };

        internal static async Task<Tuple<bool, string>> RunAsync(JToken data, CancellationToken ct)
        {
            var dash = data?["dash"] as JObject;
            var video = (dash?["video"] as JArray)?.FirstOrDefault();
            var audio = (dash?["audio"] as JArray)?.FirstOrDefault();
            if (video == null) return Tuple.Create(false, "drm-media skipped=no-dash-video");
            var sb = new StringBuilder("drm-media");
            bool clear = true;
            using (var http = new HttpClient())
            {
                http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", BilibiliClient.UserAgent);
                http.DefaultRequestHeaders.Referer = new Uri(BilibiliClient.Referer);
                foreach (var entry in new[] { Tuple.Create("video", video), Tuple.Create("audio", audio) })
                {
                    if (entry.Item2 == null) { sb.Append(' ').Append(entry.Item1).Append("=absent"); continue; }
                    clear &= await DescribeAsync(http, entry.Item1, entry.Item2, sb, ct);
                }
            }
            return Tuple.Create(clear, sb.ToString());
        }

        private static async Task<bool> DescribeAsync(HttpClient http, string kind, JToken track, StringBuilder sb, CancellationToken ct)
        {
            sb.Append(' ').Append(kind).Append('=');
            string url = (track["baseUrl"] ?? track["base_url"])?.ToString() ?? "";
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) { sb.Append("invalid-url"); return false; }
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    request.Headers.TryAppendWithoutValidation("Range", "bytes=0-65535");
                    using (var response = await http.SendRequestAsync(request).AsTask(timeout.Token))
                    {
                        var buffer = await response.Content.ReadAsBufferAsync().AsTask(timeout.Token);
                        var bytes = new byte[buffer.Length];
                        Windows.Storage.Streams.DataReader.FromBuffer(buffer).ReadBytes(bytes);
                        var text = Encoding.ASCII.GetString(bytes);
                        var found = EncryptionBoxes.Where(box => text.Contains(box)).ToArray();
                        bool mp4 = text.Contains("ftyp") || text.Contains("moov");
                        bool ok = response.IsSuccessStatusCode && mp4;
                        sb.Append(!ok ? "unreadable" : found.Length > 0 ? "encrypted" : "clear")
                            .Append("(http=").Append((int)response.StatusCode).Append(" bytes=").Append(bytes.Length)
                            .Append(" mp4=").Append(mp4 ? "1" : "0").Append(" codecs=").Append((track["codecs"]?.ToString() ?? "").Replace(' ', '_'))
                            .Append(" boxes=").Append(string.Join(",", found)).Append(')');
                        return ok && found.Length == 0;
                    }
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                ct.ThrowIfCancellationRequested();
                sb.Append("failed(").Append(ex.GetType().Name).Append(' ').Append(ex.HResult.ToString("X8")).Append(')');
                return false;
            }
        }
    }
}
