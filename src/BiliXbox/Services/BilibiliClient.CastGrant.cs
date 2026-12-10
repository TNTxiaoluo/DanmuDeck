using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Web.Http;

namespace BiliXbox.Services
{
    // Phone-account playback for official-style casts: the phone's Play command
    // carries the account's access key, which official TV receivers pass to the
    // TV playurl endpoint so the phone's account and quality rights apply and
    // the console fetches DASH straight from the CDN. Opt-in setting; the key
    // lives only in memory for the current cast and is never logged or stored.
    public sealed class CastPlaybackGrant
    {
        public CastPlaybackGrant(string accessKey, long aid, long cid, long episodeId, long seasonId)
        {
            AccessKey = accessKey ?? "";
            Aid = aid; Cid = cid; EpisodeId = episodeId; SeasonId = seasonId;
        }

        internal string AccessKey { get; }
        public long Aid { get; }
        public long Cid { get; }
        public long EpisodeId { get; }
        public long SeasonId { get; }
    }

    public sealed partial class BilibiliClient
    {
        // Interoperability values of the official TV client (as used by the
        // open-source NVA receivers); needed to sign TV playurl requests.
        private const string TvAppKey = "4ebafd7c4951b366";
        private const string TvAppSecret = "8cb98205e9b2ad3669aad0fce12a4c13";

        private volatile CastPlaybackGrant _castGrant;

        public CastPlaybackGrant CastGrant
        {
            get { return _castGrant; }
            set { _castGrant = value; }
        }

        private CastPlaybackGrant MatchingCastGrant(long cid, long episodeId)
        {
            var grant = _castGrant;
            if (grant == null || grant.AccessKey.Length == 0) return null;
            if (episodeId > 0) return grant.EpisodeId == episodeId ? grant : null;
            return cid > 0 && grant.Cid == cid ? grant : null;
        }

        public bool HasCastGrantFor(long cid, long episodeId) => MatchingCastGrant(cid, episodeId) != null;

        partial void InitializeCastGrant() => CastPlaybackSource = TryCastPlaybackJsonAsync;

        // Returns the TV playurl response shaped like the web one ({code, data}),
        // or null when the phone grant does not apply or the request fails, so
        // the caller keeps using the console's own account. A failed grant never
        // touches the console's login state.
        private async Task<JObject> TryCastPlaybackJsonAsync(long cid, long episodeId, string quality, string fnval, CancellationToken ct)
        {
            var grant = MatchingCastGrant(cid, episodeId);
            if (grant == null) return null;
            bool episode = episodeId > 0;
            var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["access_key"] = grant.AccessKey, ["mobile_access_key"] = grant.AccessKey, ["actionKey"] = "appkey",
                ["appkey"] = TvAppKey, ["build"] = "36700100", ["platform"] = "ios", ["is_proj"] = "1", ["protocol"] = "0",
                ["cid"] = Invariant(grant.Cid), ["ogv_aid"] = Invariant(grant.Aid),
                ["object_id"] = Invariant(episode ? episodeId : grant.Aid), ["playurl_type"] = episode ? "2" : "1",
                ["qn"] = quality, ["fnval"] = fnval, ["fnver"] = "0", ["fourk"] = "1",
                ["ts"] = Invariant(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            };
            string query = string.Join("&", parameters.Select(item => Uri.EscapeDataString(item.Key) + "=" + Uri.EscapeDataString(item.Value)));
            var md5 = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Md5);
            string sign = CryptographicBuffer.EncodeToHexString(md5.HashData(
                CryptographicBuffer.ConvertStringToBinary(query + TvAppSecret, BinaryStringEncoding.Utf8))).ToLowerInvariant();
            try
            {
                // A separate empty cookie jar: the console's own session is not sent.
                var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Api + "/x/tv/playurl?" + query + "&sign=" + sign));
                var root = ParseJson(await SendAsync(request, ct, (response, token) => response.Content.ReadAsStringAsync().AsTask(token),
                    new ProtectedCookieStore()));
                int code = ResponseCode(root);
                var data = root["data"] as JObject;
                if (code != 0 || data == null)
                {
                    PublishPlaybackDiagnostic("cast-grant-playurl-failed apiCode=" + code + " qn=" + quality + " fnval=" + fnval + " fallback=console-account");
                    return null;
                }
                data.AddAnnotation(new PlaybackRequestMetadata { Fnval = int.Parse(fnval, CultureInfo.InvariantCulture) });
                PublishPlaybackDiagnostic("cast-grant-playurl ok qn=" + quality + " fnval=" + fnval + " serverQuality=" + Number(data, "quality")
                    + " dash=" + (data["dash"] != null) + " accept=" + string.Join(",", (data["accept_quality"] as JArray ?? new JArray()).Select(item => item.ToString()))
                    + " isLogin=" + Str(data, "is_login") + " vip=" + Str(data, "vip_status"));
                return root;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                PublishPlaybackDiagnostic("cast-grant-playurl-error " + error.GetType().Name + " fallback=console-account");
                return null;
            }
        }
    }
}
