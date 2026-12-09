using System;
using System.Text.RegularExpressions;

namespace BiliXbox.Services
{
    // Decides whether a search query is a Bilibili id to try opening directly.
    // Only a query that is exactly one id (any digit count, e.g. av24, md5),
    // a bilibili.com / b23.tv link with an id in its path, or (in video
    // search) a full BV id anywhere is tried; the caller falls back to a
    // keyword search when the id does not resolve. Ids inside other text
    // ("AV1 编码测试", "某番 ep12") are ordinary keyword searches.
    internal static class SearchIdParser
    {
        private const string BvBody = "[1-9A-HJ-NP-Za-km-z]{10}";
        private static readonly Regex WholeId = new Regex(
            @"^(?:BV(?<bv>" + BvBody + @")|(?<kind>av|ep|ss|md)(?<id>[1-9]\d*))$", RegexOptions.IgnoreCase);
        private static readonly Regex Link = new Regex(
            @"(?:https?://)?(?:[A-Za-z0-9-]+\.)*(?:bilibili\.com|b23\.tv)(?<path>/[^\s?#]*)", RegexOptions.IgnoreCase);
        private static readonly Regex PathId = new Regex(
            @"(?<![A-Za-z0-9])(?:BV(?<bv>" + BvBody + @")|(?<kind>av|ep|ss|md)(?<id>[1-9]\d*))(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
        private static readonly Regex AnyBv = new Regex(
            @"(?<![A-Za-z0-9])BV(?<bv>" + BvBody + @")(?![A-Za-z0-9])", RegexOptions.IgnoreCase);

        // kind is "bv", "av", "ep", "ss" or "md"; bvid is set for "bv", id otherwise.
        internal static bool TryParse(string query, bool videoMode, out string kind, out string bvid, out long id)
        {
            kind = null; bvid = null; id = 0;
            query = (query ?? "").Trim();
            if (query.Length == 0) return false;
            if (Take(WholeId.Match(query), out kind, out bvid, out id)) return true;
            foreach (Match link in Link.Matches(query))
                if (Take(PathId.Match(link.Groups["path"].Value), out kind, out bvid, out id)) return true;
            return videoMode && Take(AnyBv.Match(query), out kind, out bvid, out id);
        }

        private static bool Take(Match match, out string kind, out string bvid, out long id)
        {
            kind = null; bvid = null; id = 0;
            if (!match.Success) return false;
            if (match.Groups["bv"].Success) { kind = "bv"; bvid = "BV" + match.Groups["bv"].Value; return true; }
            if (!long.TryParse(match.Groups["id"].Value, out id) || id <= 0) { id = 0; return false; }
            kind = match.Groups["kind"].Value.ToLowerInvariant();
            return true;
        }
    }
}
