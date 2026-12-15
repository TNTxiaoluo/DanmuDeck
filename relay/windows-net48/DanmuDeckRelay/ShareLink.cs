using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DanmuDeck.Relay
{
    // A pasted 哔哩哔哩 link or share text ("【标题】 https://b23.tv/xxxx") → a Play command
    // the console understands (bvid / aid / epId / roomId, same fields as NVA Play).
    internal static class ShareLink
    {
        private static readonly Regex Bv = new Regex("BV[0-9A-Za-z]{10}");
        private static readonly Regex Av = new Regex("(?i)(?:^|[^0-9A-Za-z])av(\\d{1,12})(?![0-9])");
        private static readonly Regex Ep = new Regex("(?i)(?:^|[^0-9A-Za-z/])ep(\\d{1,12})(?![0-9])|/bangumi/play/ep(\\d{1,12})");
        private static readonly Regex Ss = new Regex("(?i)/bangumi/play/ss(\\d{1,12})|(?:^|[^0-9A-Za-z])ss(\\d{1,12})(?![0-9])");
        private static readonly Regex Room = new Regex("live\\.bilibili\\.com/(?:h5/)?(\\d{1,12})");
        private static readonly Regex Short = new Regex("https?://(?:b23\\.tv|bili2233\\.cn|bili22\\.cn|bili33\\.cn|bili23\\.cn)/[0-9A-Za-z]+");
        private static readonly Regex Title = new Regex("【(.+?)】");
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(6) };

        internal sealed record Result(JsonObject Params, string Label, bool Unsupported = false);

        // Short links are followed over the network.
        internal static async Task<Result> ResolveAsync(string text)
        {
            string source = text;
            var shortLink = Short.Match(text);
            if (shortLink.Success)
            {
                string target = await FollowAsync(shortLink.Value);
                if (target != null) source = text + " " + target;
            }
            var title = Title.Match(text);
            return Parse(source, title.Success ? title.Groups[1].Value : "");
        }

        internal static Result Parse(string text, string name = "")
        {
            var p = new JsonObject();
            if (!string.IsNullOrWhiteSpace(name)) p["title"] = name;
            Match m;
            if ((m = Room.Match(text)).Success) { p["roomId"] = long.Parse(m.Groups[1].Value); return new Result(p, "直播间 " + m.Groups[1].Value); }
            if ((m = Ep.Match(text)).Success)
            {
                string id = m.Groups.Cast<Group>().Skip(1).Select(g => g.Value).First(v => v.Length > 0);
                p["epId"] = long.Parse(id);
                return new Result(p, "ep" + id);
            }
            if ((m = Bv.Match(text)).Success) { p["bvid"] = m.Value; return new Result(p, m.Value); }
            if ((m = Av.Match(text)).Success) { p["aid"] = long.Parse(m.Groups[1].Value); return new Result(p, "av" + m.Groups[1].Value); }
            if ((m = Ss.Match(text)).Success) return new Result(null, "ss" + m.Groups.Cast<Group>().Skip(1).Select(g => g.Value).First(v => v.Length > 0), true);
            return null;
        }

        // b23.tv answers 302 to the full bilibili.com URL.
        private static async Task<string> FollowAsync(string start)
        {
            string url = start;
            for (int i = 0; i < 5; ++i)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) DanmuDeckRelay");
                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                    var location = response.Headers.Location;
                    if ((int)response.StatusCode < 300 || (int)response.StatusCode > 399 || location == null) return url == start ? null : url;
                    url = new Uri(new Uri(url), location).ToString();
                    if (Bv.IsMatch(url) || Room.IsMatch(url) || url.Contains("/bangumi/")) return url;
                }
                catch (Exception) { return url == start ? null : url; }
            }
            return url;
        }
    }
}
