using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BiliXbox.Services
{
    // Message centre (replies, likes, new followers) and private messages,
    // using the website's own endpoints (message.bilibili.com).
    public sealed partial class BilibiliClient
    {
        private const string MessageVc = "https://api.vc.bilibili.com";
        private const string MessageReferer = "https://message.bilibili.com/";
        private string _messageDeviceId;

        public async Task<MessageUnread> GetMessageUnreadAsync(CancellationToken ct = default(CancellationToken))
        {
            var account = CaptureInteractionAccount(false, ct);
            var result = new MessageUnread();
            var root = await GetJsonAsync(Api + "/x/msgfeed/unread?build=0&mobi_app=web", ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            var data = RequireData(root);
            result.Replies = (int)Number(data, "reply"); result.Likes = (int)Number(data, "like"); result.At = (int)Number(data, "at");
            try
            {
                var single = await GetJsonAsync(MessageVc + "/session_svr/v1/session_svr/single_unread?unread_type=0&show_unfollow_list=1&show_dustbin=1&build=0&mobi_app=web", ct, MessageReferer);
                EnsureInteractionAccount(account, ct);
                if (ResponseCode(single) == 0)
                    result.PrivateMessages = (int)(Number(single["data"], "follow_unread") + Number(single["data"], "unfollow_unread"));
            }
            catch (BilibiliApiException) { /* The other counts still show. */ }
            return result;
        }

        public async Task<MessageFeedPage> GetReplyMessagesAsync(long cursorId = 0, long cursorTime = 0, CancellationToken ct = default(CancellationToken))
        {
            var account = CaptureInteractionAccount(false, ct);
            string url = Api + "/x/msgfeed/reply?platform=web&build=0&mobi_app=web"
                + (cursorId > 0 ? "&id=" + Invariant(cursorId) + "&reply_time=" + Invariant(cursorTime) : "");
            var root = await GetJsonAsync(url, ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            var data = RequireData(root);
            var items = new List<MessageFeedItem>();
            foreach (var row in data["items"] as JArray ?? new JArray())
            {
                var user = row["user"]; var item = row["item"];
                string text = PlainText(Str(item, "source_content")).Trim();
                if (text.Length == 0) continue;
                string target = PlainText(Str(item, "target_reply_content")).Trim();
                string title = PlainText(Str(item, "title")).Trim();
                items.Add(new MessageFeedItem
                {
                    Id = Number(row, "id"), UserMid = Number(user, "mid"), UserName = PlainText(Str(user, "nickname")),
                    Text = text, Context = target.Length > 0 ? "回复了你的评论「" + Shorten(target, 40) + "」" : title.Length > 0 ? "评论了「" + Shorten(title, 40) + "」" : "回复了你",
                    Bvid = BvidFromUri(Str(item, "uri")) ?? BvidFromUri(Str(item, "native_uri")) ?? "",
                    AvatarUrl = ImageUrl(Str(user, "avatar")),
                    // Their reply is source_id; its thread root is root_id (0 when it is a top-level comment).
                    CommentOid = Number(item, "business_id") == 1 ? Number(item, "subject_id") : 0,
                    CommentRoot = Number(item, "root_id") > 0 ? Number(item, "root_id") : Number(item, "source_id"),
                    CommentId = Number(item, "source_id"),
                    Time = Number(row, "reply_time") > 0 ? DateTimeOffset.FromUnixTimeSeconds(Number(row, "reply_time")) : (DateTimeOffset?)null
                });
            }
            var cursor = data["cursor"];
            return new MessageFeedPage { Items = items, HasMore = cursor != null && !Flag(cursor, "is_end"),
                CursorId = Number(cursor, "id"), CursorTime = Number(cursor, "time") };
        }

        // @ mentions (first page), shown together with replies.
        public async Task<IReadOnlyList<MessageFeedItem>> GetAtMessagesAsync(CancellationToken ct = default(CancellationToken))
        {
            var account = CaptureInteractionAccount(false, ct);
            var root = await GetJsonAsync(Api + "/x/msgfeed/at?platform=web&build=0&mobi_app=web", ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            var data = RequireData(root);
            var items = new List<MessageFeedItem>();
            foreach (var row in data["items"] as JArray ?? new JArray())
            {
                var user = row["user"]; var item = row["item"];
                string text = PlainText(Str(item, "source_content")).Trim();
                if (text.Length == 0) continue;
                string title = PlainText(Str(item, "title")).Trim();
                items.Add(new MessageFeedItem
                {
                    Id = Number(row, "id"), UserMid = Number(user, "mid"), UserName = PlainText(Str(user, "nickname")),
                    AvatarUrl = ImageUrl(Str(user, "avatar")), Text = text,
                    Context = "@ 了你" + (title.Length > 0 ? " ·「" + Shorten(title, 40) + "」" : ""),
                    Bvid = BvidFromUri(Str(item, "uri")) ?? BvidFromUri(Str(item, "native_uri")) ?? "",
                    CommentOid = Number(item, "business_id") == 1 ? Number(item, "subject_id") : 0,
                    CommentRoot = Number(item, "root_id") > 0 ? Number(item, "root_id") : Number(item, "source_id"),
                    CommentId = Number(item, "source_id"),
                    Time = Number(row, "at_time") > 0 ? DateTimeOffset.FromUnixTimeSeconds(Number(row, "at_time")) : (DateTimeOffset?)null
                });
            }
            return items;
        }

        public async Task<MessageFeedPage> GetLikeMessagesAsync(long cursorId = 0, long cursorTime = 0, CancellationToken ct = default(CancellationToken))
        {
            var account = CaptureInteractionAccount(false, ct);
            string url = Api + "/x/msgfeed/like?platform=web&build=0&mobi_app=web"
                + (cursorId > 0 ? "&id=" + Invariant(cursorId) + "&like_time=" + Invariant(cursorTime) : "");
            var root = await GetJsonAsync(url, ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            var data = RequireData(root);
            var total = data["total"];
            var items = new List<MessageFeedItem>();
            foreach (var row in total?["items"] as JArray ?? new JArray())
            {
                var users = row["users"] as JArray ?? new JArray();
                var first = users.FirstOrDefault();
                var item = row["item"];
                long count = Number(row, "counts");
                string names = string.Join("、", users.Take(2).Select(user => PlainText(Str(user, "nickname"))).Where(name => name.Length > 0));
                string business = Str(item, "business");
                string title = PlainText(Str(item, "title")).Trim();
                var liked = new MessageFeedItem
                {
                    Id = Number(row, "id"), UserMid = Number(first, "mid"), UserName = names,
                    Text = (count > users.Count ? names + " 等 " + Invariant(count) + " 人" : names) + " 赞了你的" + (business.Length > 0 ? business : "内容"),
                    Context = title.Length > 0 ? "「" + Shorten(title, 50) + "」" : "",
                    Bvid = BvidFromUri(Str(item, "uri")) ?? BvidFromUri(Str(item, "native_uri")) ?? "",
                    AvatarUrl = ImageUrl(Str(first, "avatar")),
                    Time = Number(row, "like_time") > 0 ? DateTimeOffset.FromUnixTimeSeconds(Number(row, "like_time")) : (DateTimeOffset?)null
                };
                // A liked comment: bilibili://comment/detail/{type}/{oid}/{root}/?…anchor={rpid}
                var detail = Regex.Match(Str(item, "native_uri"), @"comment/detail/(\d+)/(\d+)/(\d+)");
                if (detail.Success && detail.Groups[1].Value == "1")
                {
                    liked.CommentOid = long.Parse(detail.Groups[2].Value, CultureInfo.InvariantCulture);
                    liked.CommentRoot = long.Parse(detail.Groups[3].Value, CultureInfo.InvariantCulture);
                    liked.CommentId = Number(item, "item_id");
                }
                items.Add(liked);
            }
            var cursor = total?["cursor"];
            return new MessageFeedPage { Items = items, HasMore = cursor != null && !Flag(cursor, "is_end"),
                CursorId = Number(cursor, "id"), CursorTime = Number(cursor, "time") };
        }

        // Newest followers of the signed-in account.
        public async Task<MessageFeedPage> GetNewFollowersAsync(int page = 1, CancellationToken ct = default(CancellationToken))
        {
            CheckPage(page);
            var account = CaptureInteractionAccount(false, ct);
            var root = await GetJsonAsync(Api + "/x/relation/followers?vmid=" + Invariant(account.Mid) + "&pn=" + Invariant(page) + "&ps=30&order=desc", ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            var data = RequireData(root);
            var list = data["list"] as JArray ?? new JArray();
            var items = list.Select(row => new MessageFeedItem
            {
                Id = Number(row, "mid"), UserMid = Number(row, "mid"), UserName = PlainText(Str(row, "uname")),
                Text = PlainText(Str(row, "uname")) + " 关注了你", Context = PlainText(Str(row, "sign")).Trim(), AvatarUrl = ImageUrl(Str(row, "face")),
                Time = Number(row, "mtime") > 0 ? DateTimeOffset.FromUnixTimeSeconds(Number(row, "mtime")) : (DateTimeOffset?)null
            }).Where(item => item.UserMid > 0).ToList();
            return new MessageFeedPage { Items = items, HasMore = list.Count >= 30 && page < 5 };
        }

        public async Task<IReadOnlyList<PrivateSession>> GetPrivateSessionsAsync(CancellationToken ct = default(CancellationToken))
        {
            var account = CaptureInteractionAccount(false, ct);
            // session_type=4 lists every conversation; is_follow separates
            // people the account follows from 未关注人消息.
            // The list comes in pages of about 20 (newest first); end_ts is the
            // session_ts of the last row of the previous page.
            var rows = new List<JToken>();
            var unfollowed = new HashSet<long>();
            int requests = 0;
            // session_type=4 (all) ignores end_ts and repeats its first page, so
            // after it the followed/system list (1) and the unfollowed list (2)
            // are each paged by end_ts = the oldest session_ts seen.
            foreach (int type in new[] { 4, 1, 2 })
            {
                long endTs = 0;
                for (int page = 0; page < (type == 4 ? 1 : 10); ++page)
                {
                    if (requests++ > 0) await Task.Delay(250, ct);
                    var root = await GetJsonAsync(MessageVc + "/session_svr/v1/session_svr/get_sessions?session_type=" + type
                        + "&group_fold=1&unfollow_fold=" + (type == 4 ? "0" : "1") + "&sort_rule=2"
                        + (endTs > 0 ? "&end_ts=" + Invariant(endTs) : "") + "&build=0&mobi_app=web", ct, MessageReferer);
                    EnsureInteractionAccount(account, ct);
                    var data = RequireData(root);
                    var list = data["session_list"] as JArray ?? new JArray();
                    int added = 0;
                    foreach (var row in list)
                    {
                        long talker = Number(row, "talker_id"), kind = Number(row, "session_type");
                        if (type == 2 && kind == 1) unfollowed.Add(talker);
                        if (rows.Any(item => Number(item, "talker_id") == talker && Number(item, "session_type") == kind)) continue;
                        rows.Add(row); ++added;
                    }
                    long next = list.Where(row => Number(row, "session_ts") > 0).Select(row => Number(row, "session_ts")).DefaultIfEmpty(0).Min();
                    PublishPlaybackDiagnostic("message-sessions type=" + type + " page=" + page + " rows=" + list.Count + " added=" + added
                        + " hasMore=" + (data["has_more"]?.ToString() ?? "null") + " nextTs=" + next);
                    if (list.Count == 0 || (data["has_more"] != null && !MessageFlag(data, "has_more")) || next <= 0 || next == endTs) break;
                    if (page > 0 && added == 0) break;
                    endTs = next;
                }
            }
            var sessions = rows.OrderByDescending(row => Number(row, "session_ts"))
                .Where(row => Number(row, "session_type") == 1 && Number(row, "talker_id") > 0)
                .Select(row => new PrivateSession
                {
                    TalkerMid = Number(row, "talker_id"), Unread = (int)Number(row, "unread_count"),
                    Followed = !unfollowed.Contains(Number(row, "talker_id"))
                        && (row["is_follow"] == null || row["is_follow"].Type == JTokenType.Null || Number(row, "is_follow") != 0),
                    // Official / system senders (服务通知, 创作助手…) carry their own name and icon.
                    Name = PlainText(Str(row["account_info"], "name")), AvatarUrl = ImageUrl(Str(row["account_info"], "pic_url")),
                    LastText = MessageText(row["last_msg"]), LastEmotes = MessageEmotes(row["last_msg"], null),
                    Time = Number(row["last_msg"], "timestamp") > 0 ? DateTimeOffset.FromUnixTimeSeconds(Number(row["last_msg"], "timestamp")) : (DateTimeOffset?)null
                }).Take(300).ToList();
            var cards = await GetUserCardsAsync(sessions.Select(session => session.TalkerMid), ct);
            foreach (var session in sessions)
            {
                Tuple<string, string> card;
                if (session.Name.Length > 0) { if (session.AvatarUrl.Length == 0 && cards.TryGetValue(session.TalkerMid, out card)) session.AvatarUrl = card.Item2; }
                else if (cards.TryGetValue(session.TalkerMid, out card)) { session.Name = card.Item1; session.AvatarUrl = card.Item2; }
                else session.Name = SystemSessionName(session.TalkerMid);
            }
            return sessions;
        }

        public async Task<Dictionary<long, string>> GetUserNamesAsync(IEnumerable<long> mids, CancellationToken ct = default(CancellationToken))
            => (await GetUserCardsAsync(mids, ct)).ToDictionary(pair => pair.Key, pair => pair.Value.Item1);

        // Name and avatar per UID (account cards, up to 50 per request).
        private readonly Dictionary<long, Tuple<string, string>> _userCards = new Dictionary<long, Tuple<string, string>>();

        public async Task<Dictionary<long, Tuple<string, string>>> GetUserCardsAsync(IEnumerable<long> mids, CancellationToken ct = default(CancellationToken))
        {
            var result = new Dictionary<long, Tuple<string, string>>();
            var all = mids.Where(mid => mid > 0).Distinct().ToList();
            // Cards are cached: repeated look-ups trigger B站's -509 limit.
            foreach (var mid in all) { Tuple<string, string> known; if (_userCards.TryGetValue(mid, out known)) result[mid] = known; }
            var missing = all.Where(mid => !result.ContainsKey(mid)).Take(300).ToList();
            for (int start = 0; start < missing.Count; start += 50)
            {
                var ids = missing.Skip(start).Take(50);
                try
                {
                    if (start > 0) await Task.Delay(200, ct);
                    var root = await GetJsonAsync(MessageVc + "/account/v1/user/cards?uids=" + string.Join(",", ids.Select(Invariant)), ct, MessageReferer);
                    if (ResponseCode(root) != 0) break;
                    foreach (var card in root["data"] as JArray ?? new JArray())
                    {
                        long mid = Number(card, "mid"); string name = PlainText(Str(card, "name"));
                        if (mid > 0 && name.Length > 0) result[mid] = _userCards[mid] = Tuple.Create(name, ImageUrl(Str(card, "face")));
                    }
                }
                catch (BilibiliApiException) { break; /* Sessions still list by UID. */ }
            }
            return result;
        }

        public async Task<IReadOnlyList<PrivateMessage>> GetPrivateMessagesAsync(long talkerMid, CancellationToken ct = default(CancellationToken))
            => (await GetPrivateMessagePageAsync(talkerMid, 0, ct)).Messages;

        // endSeqno 0 reads the newest page (and marks it read); otherwise the
        // page of messages older than endSeqno.
        public async Task<PrivateMessagePage> GetPrivateMessagePageAsync(long talkerMid, long endSeqno, CancellationToken ct = default(CancellationToken))
        {
            CheckId(talkerMid, nameof(talkerMid));
            var account = CaptureInteractionAccount(false, ct);
            var root = await GetJsonAsync(MessageVc + "/svr_sync/v1/svr_sync/fetch_session_msgs?talker_id=" + Invariant(talkerMid)
                + "&session_type=1&size=50" + (endSeqno > 0 ? "&end_seqno=" + Invariant(endSeqno) : "") + "&build=0&mobi_app=web", ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            var data = RequireData(root);
            var pageEmotes = data["e_infos"] as JArray;
            var messages = (data["messages"] as JArray ?? new JArray()).Select(row => new PrivateMessage
            {
                SenderMid = Number(row, "sender_uid"), Text = MessageText(row), SequenceNo = Number(row, "msg_seqno"),
                MessageKey = Str(row, "msg_key"), Emotes = MessageEmotes(row, pageEmotes), ImageUrl = MessageImage(row),
                Time = Number(row, "timestamp") > 0 ? DateTimeOffset.FromUnixTimeSeconds(Number(row, "timestamp")) : (DateTimeOffset?)null
            }).Where(message => message.Text.Length > 0 && (endSeqno <= 0 || message.SequenceNo < endSeqno))
                .OrderBy(message => message.SequenceNo).ToList();
            bool hasMore = MessageFlag(data, "has_more");
            long last = endSeqno > 0 ? 0 : messages.Count > 0 ? messages.Max(message => message.SequenceNo) : 0;
            if (last > 0)
            {
                try
                {
                    await PostJsonAsync(MessageVc + "/session_svr/v1/session_svr/update_ack", new Dictionary<string, string>
                    {
                        ["talker_id"] = Invariant(talkerMid), ["session_type"] = "1", ["ack_seqno"] = Invariant(last),
                        ["build"] = "0", ["mobi_app"] = "web", ["csrf"] = account.Csrf, ["csrf_token"] = account.Csrf
                    }, ct, MessageReferer);
                }
                catch (BilibiliApiException) { /* Marking read is optional. */ }
            }
            return new PrivateMessagePage { Messages = messages, HasMore = hasMore };
        }

        // 撤回: the website recalls a message by sending msg_type 5 whose
        // content is the original msg_key (own messages, within 2 minutes).
        public async Task RecallPrivateMessageAsync(long receiverMid, string messageKey, CancellationToken ct = default(CancellationToken))
        {
            CheckId(receiverMid, nameof(receiverMid));
            if (string.IsNullOrWhiteSpace(messageKey)) throw new ArgumentException("这条消息不能撤回。", nameof(messageKey));
            await SendPrivateMessageCoreAsync(receiverMid, "5", messageKey, ct);
        }

        // 删除对话: removes the conversation from this account's list.
        public async Task RemovePrivateSessionAsync(long talkerMid, CancellationToken ct = default(CancellationToken))
        {
            CheckId(talkerMid, nameof(talkerMid));
            var account = CaptureInteractionAccount(true, ct);
            var root = await PostJsonAsync(MessageVc + "/session_svr/v1/session_svr/remove_session", new Dictionary<string, string>
            {
                ["talker_id"] = Invariant(talkerMid), ["session_type"] = "1", ["build"] = "0", ["mobi_app"] = "web",
                ["csrf"] = account.Csrf, ["csrf_token"] = account.Csrf
            }, ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            int code = ResponseCode(root);
            if (code != 0) throw ApiError(code, Str(root, "message"));
        }

        public async Task SendPrivateMessageAsync(long receiverMid, string text, CancellationToken ct = default(CancellationToken))
        {
            CheckId(receiverMid, nameof(receiverMid));
            text = (text ?? "").Trim();
            if (text.Length == 0) throw new ArgumentException("消息不能为空。", nameof(text));
            if (text.Length > 500) throw new ArgumentException("一条私信最多 500 个字。", nameof(text));
            await SendPrivateMessageCoreAsync(receiverMid, "1", JsonConvert.SerializeObject(new Dictionary<string, string> { ["content"] = text }), ct);
        }

        private async Task SendPrivateMessageCoreAsync(long receiverMid, string type, string content, CancellationToken ct)
        {
            var account = CaptureInteractionAccount(true, ct);
            if (_messageDeviceId == null) _messageDeviceId = Guid.NewGuid().ToString().ToUpperInvariant();
            // The website signs the sender, receiver and device id in the query.
            string query = await SignedQueryAsync(new Dictionary<string, string>
            {
                ["w_sender_uid"] = Invariant(account.Mid), ["w_receiver_id"] = Invariant(receiverMid), ["w_dev_id"] = _messageDeviceId
            }, ct);
            var root = await PostJsonAsync(MessageVc + "/web_im/v1/web_im/send_msg?" + query, new Dictionary<string, string>
            {
                ["msg[sender_uid]"] = Invariant(account.Mid), ["msg[receiver_id]"] = Invariant(receiverMid), ["msg[receiver_type]"] = "1",
                ["msg[msg_type]"] = type, ["msg[msg_status]"] = "0", ["msg[dev_id]"] = _messageDeviceId,
                ["msg[timestamp]"] = Invariant(DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ["msg[new_face_version]"] = "0",
                ["msg[content]"] = content,
                ["from_firework"] = "0", ["build"] = "0", ["mobi_app"] = "web", ["csrf"] = account.Csrf, ["csrf_token"] = account.Csrf
            }, ct, MessageReferer);
            EnsureInteractionAccount(account, ct);
            int code = ResponseCode(root);
            if (code != 0) throw ApiError(code, Str(root, "message"));
        }

        private Dictionary<string, LiveEmote> _emoteMap;
        private List<EmotePackage> _emotePackages;

        // The account's emote packages in panel order (default faces, bought
        // and collected decoration packs), for the private-message picker.
        public async Task<IReadOnlyList<EmotePackage>> GetEmotePackagesAsync(CancellationToken ct = default(CancellationToken))
        {
            if (_emotePackages != null) return _emotePackages;
            await GetEmoteMapAsync(ct);
            return (IReadOnlyList<EmotePackage>)_emotePackages ?? Array.Empty<EmotePackage>();
        }

        // The account's emote panel ([doge] → image), used to draw emotes in
        // private messages and message-centre text, which carry no image map.
        public async Task<IReadOnlyDictionary<string, LiveEmote>> GetEmoteMapAsync(CancellationToken ct = default(CancellationToken))
        {
            if (_emoteMap != null) return _emoteMap;
            var map = new Dictionary<string, LiveEmote>(StringComparer.Ordinal);
            var packages = new List<EmotePackage>();
            foreach (var business in new[] { "reply", "dynamic" })
            {
                try
                {
                    var root = await GetJsonAsync(Api + "/x/emote/user/panel/web?business=" + business, ct, MessageReferer);
                    if (ResponseCode(root) != 0) continue;
                    foreach (var package in root["data"]?["packages"] as JArray ?? new JArray())
                    {
                        long id = Number(package, "id");
                        var entries = new List<LiveEmote>();
                        foreach (var emote in package["emote"] as JArray ?? new JArray())
                        {
                            string text = Str(emote, "text"), url = ImageUrl(Str(emote, "url"));
                            if (text.Length < 2 || text.Length > 40 || url.Length == 0) continue;
                            var entry = new LiveEmote { Text = text, ImageUrl = url };
                            // Only [text] emotes can be sent as text in a private message.
                            if (text.StartsWith("[", StringComparison.Ordinal)) entries.Add(entry);
                            if (!map.ContainsKey(text)) map[text] = entry;
                        }
                        if (entries.Count > 0 && !packages.Any(item => item.Id == id))
                            packages.Add(new EmotePackage { Id = id, Name = PlainText(Str(package, "text")), Emotes = entries });
                    }
                }
                catch (BilibiliApiException) { }
            }
            if (map.Count > 0) { _emoteMap = map; _emotePackages = packages; }
            return map;
        }

        // Splits "[xxx]" tokens found in the map into image parts.
        public static IReadOnlyList<CommentContentPart> SplitEmotes(string text, IReadOnlyDictionary<string, LiveEmote> map)
        {
            var parts = new List<CommentContentPart>();
            if (string.IsNullOrEmpty(text) || map == null || map.Count == 0) return parts;
            int plain = 0, images = 0;
            foreach (Match match in Regex.Matches(text, @"\[[^\[\]\r\n]{1,38}\]"))
            {
                LiveEmote emote;
                if (images >= 40 || !map.TryGetValue(match.Value, out emote)) continue;
                if (match.Index > plain) parts.Add(new CommentContentPart { Text = text.Substring(plain, match.Index - plain) });
                parts.Add(new CommentContentPart { ImageUrl = emote.ImageUrl, AltText = emote.Text });
                plain = match.Index + match.Length; ++images;
            }
            if (images == 0) return new List<CommentContentPart>();
            if (plain < text.Length) parts.Add(new CommentContentPart { Text = text.Substring(plain) });
            return parts;
        }

        // The thread root of a video comment, for opening it from a message.
        public async Task<CommentItem> GetCommentThreadRootAsync(long aid, long rootRpid, CancellationToken ct = default(CancellationToken))
        {
            CheckId(aid, nameof(aid)); CheckId(rootRpid, nameof(rootRpid));
            var account = CaptureCommentReadAccount();
            var data = RequireData(await GetJsonAsync(Api + "/x/v2/reply/reply?type=1&oid=" + Invariant(aid)
                + "&root=" + Invariant(rootRpid) + "&ps=1&pn=1", ct));
            var root = data["root"];
            if (root == null || root.Type == JTokenType.Null || Number(root, "rpid") != rootRpid)
                throw new BilibiliApiException(-1, "这条评论可能已被删除，或暂时无法查看。");
            var item = MapCommentItem(root, false);
            AttachCommentContext(new List<CommentItem> { item }, aid, 1, account, Number(data["upper"], "mid"));
            return item;
        }

        private static bool MessageFlag(JToken data, string key)
        {
            var value = data?[key];
            if (value == null || value.Type == JTokenType.Null) return false;
            if (value.Type == JTokenType.Boolean) return (bool)value;
            string text = value.ToString();
            return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        // msg_type 2 (picture): {"url":…,"width":…,"height":…}.
        private static string MessageImage(JToken message)
        {
            if (message == null || Number(message, "msg_type") != 2) return "";
            try
            {
                string raw = Str(message, "content");
                if (!raw.StartsWith("{", StringComparison.Ordinal)) return "";
                return ImageUrl(Str(JObject.Parse(raw), "url"));
            }
            catch (JsonException) { return ""; }
        }

        // e_infos lists the emote images a message (or a page of messages) uses.
        private static IReadOnlyList<LiveEmote> MessageEmotes(JToken message, JArray page)
        {
            var result = new List<LiveEmote>();
            foreach (var source in new[] { message?["e_infos"] as JArray, page })
            foreach (var info in source ?? new JArray())
            {
                string text = Str(info, "text"), url = ImageUrl(Str(info, "url"));
                if (text.Length < 2 || url.Length == 0 || result.Any(item => item.Text == text)) continue;
                int size = (int)Number(info, "size");
                result.Add(new LiveEmote { Text = text, ImageUrl = url, Width = size > 1 ? 2 : 1, Height = 1 });
            }
            return result;
        }

        // msg_type 1 is text ({"content":…}); others get a short label.
        private static string MessageText(JToken message)
        {
            if (message == null || message.Type == JTokenType.Null) return "";
            int type = (int)Number(message, "msg_type");
            string raw = Str(message, "content");
            JObject content = null;
            try { if (raw.StartsWith("{", StringComparison.Ordinal)) content = JObject.Parse(raw); } catch (JsonException) { }
            switch (type)
            {
                case 1: return PlainText(content != null ? Str(content, "content") : raw).Trim();
                case 2: return "[图片]";
                case 5: return "[消息已撤回]";
                case 6: return "[表情]";
                case 7: return "[分享] " + PlainText(Str(content, "title")).Trim();
                case 10: case 11: case 12: case 13: return "[通知] " + PlainText(Str(content, "title")).Trim();
                default: return content != null && Str(content, "content").Length > 0 ? PlainText(Str(content, "content")).Trim() : "[暂不支持显示的消息]";
            }
        }

        // Fallback names for Bilibili's system senders when the session does
        // not include account_info.
        private static string SystemSessionName(long mid)
        {
            switch (mid)
            {
                case 844424930131964: return "社区中心";
                case 844424930131965: return "服务通知";
                case 844424930131966: return "创作助手";
                default: return mid > 844424930000000L ? "系统通知" : "UID " + Invariant(mid);
            }
        }

        private static string BvidFromUri(string uri)
        {
            var match = Regex.Match(uri ?? "", "BV[0-9A-Za-z]{10}");
            return match.Success ? match.Value : null;
        }

        private static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "…";
    }
}
