using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Web.Http;

namespace BiliXbox.Services
{
    // Windows transport for DrmMediaCheck: fetch the head of a media file with
    // the same User-Agent and Referer used by normal playback requests.
    internal static class DrmMediaInspector
    {
        internal static async Task<Tuple<int, byte[]>> FetchHeadAsync(Uri uri, CancellationToken ct)
        {
            using (var http = new HttpClient())
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", BilibiliClient.UserAgent);
                http.DefaultRequestHeaders.Referer = new Uri(BilibiliClient.Referer);
                request.Headers.TryAppendWithoutValidation("Range", "bytes=0-" + (DrmMediaCheck.HeadBytes - 1));
                using (var response = await http.SendRequestAsync(request).AsTask(ct))
                {
                    var buffer = await response.Content.ReadAsBufferAsync().AsTask(ct);
                    uint length = Math.Min(buffer.Length, (uint)DrmMediaCheck.HeadBytes);
                    var bytes = new byte[length];
                    Windows.Storage.Streams.DataReader.FromBuffer(buffer).ReadBytes(bytes);
                    return Tuple.Create((int)response.StatusCode, bytes);
                }
            }
        }
    }
}
