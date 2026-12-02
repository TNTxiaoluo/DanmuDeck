using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    // Optional social page (设置 → 社交功能), opened from the account page:
    // 回复与@ / 收到的赞 / 新增粉丝 on top, private messages below (people the
    // account follows first, the rest under 未关注人消息). Emotes are drawn as
    // images; replies and liked comments open the exact comment thread.
    public sealed partial class MainPage
    {
        private MessageUnread _messageUnread;
        private DateTimeOffset _messageUnreadCheckedAt = DateTimeOffset.MinValue;
        private static readonly SolidColorBrush MessageText = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF7));
        private static readonly SolidColorBrush MessageSecondary = new SolidColorBrush(Color.FromArgb(170, 0xF2, 0xF2, 0xF7));
        private IReadOnlyDictionary<string, LiveEmote> _messageEmotes;

        private async Task RefreshMessageUnreadAsync(bool force = false)
        {
            if (_disposed || !_api.IsLoggedIn || !SocialSettings.Enabled) { _messageUnread = null; UpdateMessagesButton(); return; }
            if (!force && DateTimeOffset.UtcNow - _messageUnreadCheckedAt < TimeSpan.FromMinutes(1)) return;
            _messageUnreadCheckedAt = DateTimeOffset.UtcNow;
            try { _messageUnread = await _api.GetMessageUnreadAsync(); }
            catch (Exception) { /* The entry still opens the page. */ }
            UpdateMessagesButton();
        }

        private void UpdateMessagesButton()
        {
            bool enabled = SocialSettings.Enabled && _api.IsLoggedIn;
            AccountLibrary.SetMessagesEntry(enabled, enabled ? _messageUnread?.Total ?? 0 : 0);
        }

        private async Task<IReadOnlyDictionary<string, LiveEmote>> MessageEmotesAsync()
        {
            if (_messageEmotes != null && _messageEmotes.Count > 0) return _messageEmotes;
            try { _messageEmotes = await _api.GetEmoteMapAsync(); }
            catch (Exception) { _messageEmotes = new Dictionary<string, LiveEmote>(); }
            return _messageEmotes;
        }

        // Text with [emote] tokens drawn as images.
        private FrameworkElement RichMessageText(string text, IReadOnlyDictionary<string, LiveEmote> emotes, double size, double width,
            IReadOnlyList<LiveEmote> own = null)
        {
            // The message's own emotes (the sender's decorations) win over the
            // viewer's emote panel.
            if (own != null && own.Count > 0)
            {
                var merged = new Dictionary<string, LiveEmote>(StringComparer.Ordinal);
                if (emotes != null) foreach (var pair in emotes) merged[pair.Key] = pair.Value;
                foreach (var emote in own) merged[emote.Text] = emote;
                emotes = merged;
            }
            var parts = BilibiliClient.SplitEmotes(text, emotes);
            if (parts.Count > 0) return LiveRichContent.Wrapped(parts, size, width, 0xF2F2F7);
            return new TextBlock { Text = text ?? "", FontSize = size, TextWrapping = TextWrapping.Wrap, MaxWidth = width, Foreground = MessageText };
        }

        private static string MessageTime(DateTimeOffset? time)
        {
            if (!time.HasValue) return "";
            var local = time.Value.ToLocalTime();
            var age = DateTimeOffset.Now - local;
            if (age.TotalMinutes < 1) return "刚刚";
            if (age.TotalHours < 1) return (int)age.TotalMinutes + " 分钟前";
            if (age.TotalHours < 24) return (int)age.TotalHours + " 小时前";
            return local.ToString(local.Year == DateTimeOffset.Now.Year ? "M月d日" : "yyyy年M月d日", CultureInfo.InvariantCulture);
        }

        // A list row: avatar, title line, optional rich body, secondary line.
        private Button MessageRow(string avatar, string title, FrameworkElement body, string detail, Action action)
        {
            var row = CreateTvPanelRow("", action);
            row.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var grid = new Grid { ColumnSpacing = 16 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var face = new AvatarView { Width = 52, Height = 52, VerticalAlignment = VerticalAlignment.Top };
            if (!string.IsNullOrEmpty(avatar)) face.Url = avatar;
            grid.Children.Add(face);
            var text = new StackPanel { Spacing = 4 };
            text.Children.Add(new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = MessageText, TextTrimming = TextTrimming.CharacterEllipsis });
            if (body != null) text.Children.Add(body);
            if (!string.IsNullOrWhiteSpace(detail))
                text.Children.Add(new TextBlock { Text = detail, FontSize = 15, Foreground = MessageSecondary, TextWrapping = TextWrapping.Wrap, MaxLines = 2 });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            row.Content = grid;
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(row, title + " " + detail);
            return row;
        }

        private async Task<bool> EnsureMessageLoginAsync()
        {
            if (_api.IsLoggedIn) return true;
            await ShowLoginAsync();
            return _api.IsLoggedIn;
        }

        private async Task ShowMessagesAsync()
        {
            if (_disposed || _dialogOpen || !await EnsureMessageLoginAsync()) return;
            while (!_disposed)
            {
                await RefreshMessageUnreadAsync(true);
                var unread = _messageUnread ?? new MessageUnread();
                int choice = 0; PrivateSession chosenSession = null; bool unfollowed = false;
                var content = new StackPanel { Spacing = 14 };
                var tiles = new List<Button>();
                var sessionRows = new List<Button>();
                var tileRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, HorizontalAlignment = HorizontalAlignment.Center };
                void Tile(int value, string glyph, string label, int count)
                {
                    var button = CreateTvPanelRow("", () => { choice = value; FinishTvPanel(true); });
                    button.Width = 260; button.Height = 150;
                    var stack = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    stack.Children.Add(new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center });
                    stack.Children.Add(new TextBlock { Text = label + (count > 0 ? "  " + (count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture)) : ""),
                        FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center });
                    button.Content = stack; button.HorizontalContentAlignment = HorizontalAlignment.Center;
                    Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, label + (count > 0 ? "，" + count + " 条未读" : ""));
                    tiles.Add(button); tileRow.Children.Add(button);
                }
                Tile(1, "", "回复与@", unread.Replies + unread.At);
                Tile(2, "", "收到的赞", unread.Likes);
                Tile(3, "", "新增粉丝", 0);
                content.Children.Add(tileRow);
                content.Children.Add(new TextBlock { Text = "私信" + (unread.PrivateMessages > 0 ? "（" + unread.PrivateMessages + " 条未读）" : ""),
                    FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = MessageText, Margin = new Thickness(4, 10, 0, 0) });
                var notice = new TextBlock { Text = "正在读取私信…", FontSize = 16, Foreground = MessageSecondary, TextWrapping = TextWrapping.Wrap };
                var sessionList = new StackPanel { Spacing = 8 };
                content.Children.Add(notice); content.Children.Add(sessionList);
                var rows = new List<Button>(tiles);
                int lastTile = 0;
                var owner = new CancellationTokenSource();

                async Task LoadSessionsAsync()
                {
                    try
                    {
                        var sessions = await _api.GetPrivateSessionsAsync(owner.Token);
                        var emotes = await MessageEmotesAsync();
                        if (owner.IsCancellationRequested) return;
                        var followed = sessions.Where(item => item.Followed).ToList();
                        var others = sessions.Where(item => !item.Followed).ToList();
                        notice.Visibility = followed.Count == 0 && others.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                        notice.Text = "还没有私信。可以在 UP 主主页点「私信」发起对话。";
                        foreach (var session in followed)
                        {
                            var entry = session;
                            var row = MessageRow(entry.AvatarUrl, entry.Name + (entry.Unread > 0 ? "  ·  " + entry.Unread + " 条未读" : ""),
                                RichMessageText(entry.LastText, emotes, 16, 1300, entry.LastEmotes), MessageTime(entry.Time),
                                () => { chosenSession = entry; FinishTvPanel(true); });
                            sessionRows.Add(row); rows.Add(row); sessionList.Children.Add(row);
                        }
                        if (others.Count > 0)
                        {
                            int othersUnread = others.Sum(item => item.Unread);
                            var latest = others.OrderByDescending(item => item.Time ?? DateTimeOffset.MinValue).First();
                            var row = MessageRow("", "未关注人消息" + (othersUnread > 0 ? "  ·  " + othersUnread + " 条未读" : ""),
                                null, latest.Name + "：" + latest.LastText, () => { unfollowed = true; FinishTvPanel(true); });
                            sessionRows.Add(row); rows.Add(row); sessionList.Children.Add(row);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { if (!owner.IsCancellationRequested) notice.Text = "私信读取失败：" + Friendly(ex); }
                }

                _tvPanelGridNavigation = (direction, focused) =>
                {
                    int tile = tiles.IndexOf(focused), session = sessionRows.IndexOf(focused);
                    Button target = null;
                    if (tile >= 0)
                    {
                        lastTile = tile;
                        if (direction == PlayerDirection.Left) target = tiles[Math.Max(0, tile - 1)];
                        else if (direction == PlayerDirection.Right) target = tiles[Math.Min(tiles.Count - 1, tile + 1)];
                        else if (direction == PlayerDirection.Down) target = sessionRows.FirstOrDefault();
                        else target = TvPanelCloseButton;
                    }
                    else if (session >= 0)
                    {
                        if (direction == PlayerDirection.Up) target = session == 0 ? tiles[lastTile] : sessionRows[session - 1];
                        else if (direction == PlayerDirection.Down) target = sessionRows[Math.Min(sessionRows.Count - 1, session + 1)];
                    }
                    else if (direction == PlayerDirection.Down || focused == null) target = tiles[lastTile];
                    if (target != null) FocusGamepadControl(target);
                    return true;
                };
                double width = TvPanelBox.Width;
                var alignment = TvPanelBox.HorizontalAlignment;
                TvPanelBox.Width = double.NaN; TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
                bool accepted;
                try
                {
                    var shown = ShowTvPanelAsync("消息", content, rows, tiles[0]);
                    _ = LoadSessionsAsync();
                    accepted = await shown;
                }
                finally
                {
                    owner.Cancel(); owner.Dispose();
                    _tvPanelGridNavigation = null;
                    TvPanelBox.Width = width; TvPanelBox.HorizontalAlignment = alignment;
                }
                if (!accepted || _disposed) { await RefreshMessageUnreadAsync(true); return; }
                bool leave = false;
                if (choice > 0) leave = await ShowMessageFeedAsync(choice);
                else if (chosenSession != null) await ShowConversationAsync(chosenSession.TalkerMid, chosenSession.Name, chosenSession.AvatarUrl);
                else if (unfollowed) leave = await ShowUnfollowedSessionsAsync();
                if (leave) return;
            }
        }

        private async Task<bool> ShowUnfollowedSessionsAsync()
        {
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            var notice = new TextBlock { Text = "正在读取…", FontSize = 16, Foreground = MessageSecondary, TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(notice);
            PrivateSession chosen = null;
            var owner = new CancellationTokenSource();
            async Task LoadAsync()
            {
                try
                {
                    var sessions = (await _api.GetPrivateSessionsAsync(owner.Token)).Where(item => !item.Followed).ToList();
                    var emotes = await MessageEmotesAsync();
                    if (owner.IsCancellationRequested) return;
                    notice.Text = sessions.Count == 0 ? "没有未关注人的私信。" : "";
                    notice.Visibility = sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    foreach (var session in sessions)
                    {
                        var entry = session;
                        var row = MessageRow(entry.AvatarUrl, entry.Name + (entry.Unread > 0 ? "  ·  " + entry.Unread + " 条未读" : ""),
                            RichMessageText(entry.LastText, emotes, 16, 1300, entry.LastEmotes), MessageTime(entry.Time), () => { chosen = entry; FinishTvPanel(true); });
                        rows.Add(row); panel.Children.Add(row);
                    }
                    if (rows.Count > 0) FocusGamepadControl(rows[0]);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) notice.Text = "读取失败：" + Friendly(ex); }
            }
            bool accepted = await ShowWidePanelAsync("未关注人消息 · B 返回", panel, rows, LoadAsync, owner);
            if (!accepted || chosen == null || _disposed) return false;
            await ShowConversationAsync(chosen.TalkerMid, chosen.Name, chosen.AvatarUrl);
            return false;
        }

        private async Task<bool> ShowWidePanelAsync(string title, FrameworkElement content, List<Button> rows, Func<Task> load, CancellationTokenSource owner)
        {
            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN; TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            try
            {
                var shown = ShowTvPanelAsync(title, content, rows);
                _ = load();
                return await shown;
            }
            finally
            {
                owner.Cancel(); owner.Dispose();
                TvPanelBox.Width = width; TvPanelBox.HorizontalAlignment = alignment;
            }
        }

        // Returns true when a video or a profile was opened from the list.
        private async Task<bool> ShowMessageFeedAsync(int kind)
        {
            string title = kind == 1 ? "回复与@" : kind == 2 ? "收到的赞" : "新增粉丝";
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            var notice = new TextBlock { Text = "正在读取…", FontSize = 16, Foreground = MessageSecondary, TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(notice);
            MessageFeedItem chosen = null;
            Button more = null;
            long cursorId = 0, cursorTime = 0; int page = 1; bool first = true;
            var owner = new CancellationTokenSource();

            async Task LoadAsync()
            {
                if (more != null) { panel.Children.Remove(more); rows.Remove(more); more = null; }
                try
                {
                    var emotes = await MessageEmotesAsync();
                    MessageFeedPage result;
                    var items = new List<MessageFeedItem>();
                    if (kind == 1)
                    {
                        result = await _api.GetReplyMessagesAsync(cursorId, cursorTime, owner.Token);
                        items.AddRange(result.Items);
                        if (first)
                        {
                            try { items.AddRange(await _api.GetAtMessagesAsync(owner.Token)); } catch (BilibiliApiException) { }
                            items = items.OrderByDescending(item => item.Time ?? DateTimeOffset.MinValue).ToList();
                        }
                    }
                    else if (kind == 2) { result = await _api.GetLikeMessagesAsync(cursorId, cursorTime, owner.Token); items.AddRange(result.Items); }
                    else { result = await _api.GetNewFollowersAsync(page, owner.Token); items.AddRange(result.Items); }
                    first = false;
                    if (owner.IsCancellationRequested) return;
                    foreach (var item in items)
                    {
                        var entry = item;
                        FrameworkElement body = kind == 1 ? RichMessageText(entry.Text, emotes, 17, 1300) : null;
                        string heading = kind == 1 ? entry.UserName : kind == 2 ? entry.Text : entry.UserName + " 关注了你";
                        string detail = string.Join(" · ", new[] { entry.Context, MessageTime(entry.Time) }.Where(part => !string.IsNullOrWhiteSpace(part)));
                        var row = MessageRow(entry.AvatarUrl, heading, body, detail, () => { chosen = entry; FinishTvPanel(true); });
                        rows.Add(row); panel.Children.Add(row);
                    }
                    notice.Text = rows.Count == 0 ? "这里还没有消息。" : "";
                    notice.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    cursorId = result.CursorId; cursorTime = result.CursorTime; ++page;
                    if (result.HasMore)
                    {
                        more = CreateTvPanelRow("加载更多", () => { var _ = LoadAsync(); });
                        more.HorizontalAlignment = HorizontalAlignment.Stretch;
                        rows.Add(more); panel.Children.Add(more);
                    }
                    if (rows.Count > 0 && !(FocusManager.GetFocusedElement() is Button focused && rows.Contains(focused))) FocusGamepadControl(rows[0]);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) { notice.Visibility = Visibility.Visible; notice.Text = title + "读取失败：" + Friendly(ex); } }
            }

            bool accepted = await ShowWidePanelAsync(title + " · A 打开 · B 返回", panel, rows, LoadAsync, owner);
            if (!accepted || chosen == null || _disposed) return false;
            if (chosen.CommentRoot > 0 && chosen.CommentOid > 0 && chosen.Bvid.Length > 0)
            { await OpenCommentFromMessageAsync(chosen.Bvid, chosen.CommentRoot); return true; }
            if (chosen.Bvid.Length > 0) { await OpenVideoAsync(chosen.Bvid); return true; }
            if (chosen.UserMid > 0)
            {
                await OpenUserHomeAsync(new UserSearchItem { Mid = chosen.UserMid, Name = chosen.UserName, AvatarUrl = chosen.AvatarUrl });
                return true;
            }
            SetStatus("这条消息对应的内容暂时无法在客户端打开。");
            return false;
        }

        // Opens the video paused with its comments drawer on the comment's thread.
        private async Task OpenCommentFromMessageAsync(string bvid, long rootId)
        {
            await OpenVideoAsync(bvid, null, new CreatorPlaybackBookmark { Bvid = bvid, Playing = false, Quality = _preferredQuality });
            if (_disposed || _video?.Bvid != bvid || _watchCts == null) return;
            _viewingReplies = false;
            _playerUi.Open(PlayerDrawer.Comments, DateTimeOffset.UtcNow); ApplyPlayerUi();
            if (!_loadingComments && (_lastCommentResult == null || _commentsLoadFailed)) _ = LoadCommentsAsync(true);
            try
            {
                var root = await _api.GetCommentThreadRootAsync(_video.Aid, rootId, _watchCts.Token);
                if (_disposed || _video?.Bvid != bvid) return;
                await OpenReplyThreadAsync(root);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!_disposed) SetStatus("评论未能打开：" + Friendly(ex)); }
        }

        private async Task ShowConversationAsync(long mid, string name, string avatar = null)
        {
            if (_disposed || _dialogOpen || mid <= 0 || !await EnsureMessageLoginAsync()) return;
            if (mid == (_api.CurrentUser?.Mid ?? 0)) { SetStatus("不能给自己发私信。"); return; }
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(avatar))
            {
                try
                {
                    var cards = await _api.GetUserCardsAsync(new[] { mid });
                    Tuple<string, string> card;
                    if (cards.TryGetValue(mid, out card)) { if (string.IsNullOrWhiteSpace(name)) name = card.Item1; avatar = card.Item2; }
                }
                catch (Exception) { }
                if (string.IsNullOrWhiteSpace(name)) name = "UID " + mid;
            }
            long me = _api.CurrentUser?.Mid ?? 0;
            string myAvatar = _api.CurrentUser?.AvatarUrl ?? "";
            var panel = new StackPanel { Spacing = 10 };
            var rows = new List<Button>();
            var editorCell = new Grid();
            var status = new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap, Foreground = MessageSecondary };
            var list = new StackPanel { Spacing = 12, Margin = new Thickness(0, 8, 0, 0) };
            var owner = new CancellationTokenSource();
            Button send = null;
            send = CreateTvPanelRow("发送消息", () => { var _ = ComposeAsync(); });
            var refresh = CreateTvPanelRow("刷新", () => { var _ = LoadAsync(); });
            foreach (var row in new[] { send, refresh }) { row.HorizontalAlignment = HorizontalAlignment.Stretch; rows.Add(row); }
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            header.Children.Add(new AvatarView { Width = 56, Height = 56, Url = avatar ?? "" });
            header.Children.Add(new TextBlock { Text = name, FontSize = 24, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = MessageText });
            panel.Children.Add(header);
            editorCell.Children.Add(send);
            panel.Children.Add(editorCell); panel.Children.Add(refresh);
            panel.Children.Add(status); panel.Children.Add(list);

            async Task LoadAsync()
            {
                status.Text = "正在读取对话…";
                try
                {
                    var messages = await _api.GetPrivateMessagesAsync(mid, owner.Token);
                    var emotes = await MessageEmotesAsync();
                    if (owner.IsCancellationRequested) return;
                    list.Children.Clear();
                    // Newest first, directly under the buttons.
                    foreach (var message in messages.AsEnumerable().Reverse())
                    {
                        bool mine = message.SenderMid == me;
                        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };
                        var bubble = new StackPanel { Spacing = 4 };
                        bubble.Children.Add(new TextBlock { Text = (mine ? "我" : name) + " · " + MessageTime(message.Time), FontSize = 14, Foreground = MessageSecondary });
                        bubble.Children.Add(RichMessageText(message.Text, emotes, 19, 860, message.Emotes));
                        var border = new Border
                        {
                            Background = new SolidColorBrush(mine ? Color.FromArgb(90, 251, 114, 153) : Color.FromArgb(40, 255, 255, 255)),
                            CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 10, 16, 12), MaxWidth = 900, Child = bubble
                        };
                        var face = new AvatarView { Width = 44, Height = 44, VerticalAlignment = VerticalAlignment.Top, Url = mine ? myAvatar : avatar ?? "" };
                        if (mine) { line.Children.Add(border); line.Children.Add(face); }
                        else { line.Children.Add(face); line.Children.Add(border); }
                        list.Children.Add(line);
                    }
                    status.Text = messages.Count == 0 ? "还没有消息，选「发送消息」开始对话。" : "最新的消息在最上面 · 右摇杆滚动";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) status.Text = "对话读取失败：" + Friendly(ex); }
            }

            async Task ComposeAsync()
            {
                if (_activeInlineTextInput != null) return;
                var editor = new TextBox { PlaceholderText = "给 " + name + " 发私信（可输入 [doge] 这类表情）", MaxLength = 500, FontSize = 20, MinHeight = 56,
                    Padding = new Thickness(18, 12, 18, 10), AcceptsReturn = false, IsSpellCheckEnabled = false };
                editorCell.Children.Add(editor); send.Visibility = Visibility.Collapsed;
                bool submitted;
                try { submitted = await ShowInlineTextInputAsync(editor, true); }
                finally { editorCell.Children.Remove(editor); send.Visibility = Visibility.Visible; }
                string text = editor.Text?.Trim() ?? "";
                if (IsTvPanelOpen) FocusGamepadControl(send);
                if (text.Length == 0 || owner.IsCancellationRequested) return;
                status.Text = "正在发送…";
                try { await _api.SendPrivateMessageAsync(mid, text, owner.Token); await LoadAsync(); status.Text = "已发送。"; }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) status.Text = "发送失败：" + Friendly(ex); }
            }

            _tvPanelScrollsContent = true;
            try { await ShowWidePanelAsync("私信 · B 返回", panel, rows, LoadAsync, owner); }
            finally { _tvPanelScrollsContent = false; }
        }

        // 分享: send the current video to a private-message contact.
        private async Task SharePausedVideoAsync()
        {
            var video = _video;
            if (_disposed || _dialogOpen || video == null || string.IsNullOrEmpty(video.Bvid) || !SocialSettings.Enabled) return;
            if (!_api.IsLoggedIn) { PausedRecommendationNotice.Text = "分享给私信联系人需要先登录。"; return; }
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            var notice = new TextBlock { Text = "正在读取私信联系人…", FontSize = 16, Foreground = MessageSecondary, TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(new TextBlock { Text = "「" + video.Title + "」", FontSize = 17, TextWrapping = TextWrapping.Wrap, Foreground = MessageText });
            panel.Children.Add(notice);
            PrivateSession chosen = null;
            var owner = new CancellationTokenSource();
            async Task LoadAsync()
            {
                try
                {
                    var sessions = await _api.GetPrivateSessionsAsync(owner.Token);
                    if (owner.IsCancellationRequested) return;
                    if (sessions.Count == 0) { notice.Text = "还没有私信联系人。先在 UP 主主页点「私信」发起一次对话，之后就能分享。"; return; }
                    notice.Text = "选择要分享给谁：";
                    foreach (var session in sessions.OrderByDescending(item => item.Followed).Take(40))
                    {
                        var entry = session;
                        var row = MessageRow(entry.AvatarUrl, entry.Name, null, entry.Followed ? "" : "未关注", () => { chosen = entry; FinishTvPanel(true); });
                        rows.Add(row); panel.Children.Add(row);
                    }
                    FocusGamepadControl(rows[0]);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) notice.Text = "联系人读取失败：" + Friendly(ex); }
            }
            var shown = ShowTvPanelAsync("分享视频", panel, rows);
            _ = LoadAsync();
            bool accepted;
            try { accepted = await shown; }
            finally { owner.Cancel(); owner.Dispose(); }
            if (!accepted || chosen == null || _disposed) return;
            string text = video.Title + "\nhttps://www.bilibili.com/video/" + video.Bvid;
            try
            {
                await _api.SendPrivateMessageAsync(chosen.TalkerMid, text);
                PausedRecommendationNotice.Text = "已分享给 " + chosen.Name + "。";
                SetStatus("已分享给 " + chosen.Name);
            }
            catch (Exception ex) { PausedRecommendationNotice.Text = "分享失败：" + Friendly(ex); SetStatus("分享失败：" + Friendly(ex)); }
        }

        private async void PausedShare_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            await SharePausedVideoAsync();
        }
    }
}
