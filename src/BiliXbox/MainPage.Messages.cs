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
using Windows.System;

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
        private static readonly SolidColorBrush MessageText = AppTheme.Brush(255, 0xF2, 0xF2, 0xF7);
        private static readonly SolidColorBrush MessageSecondary = AppTheme.Brush(170, 0xF2, 0xF2, 0xF7);
        private IReadOnlyDictionary<string, LiveEmote> _messageEmotes;
        private IReadOnlyList<PrivateSession> _lastPrivateSessions;
        private DateTimeOffset _lastPrivateSessionsAt;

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
            row.Style = (Style)Application.Current.Resources["TvOutlineRowButtonStyle"];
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
                    button.Style = (Style)Application.Current.Resources["TvOutlineRowButtonStyle"];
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

                void RenderSessions(IReadOnlyList<PrivateSession> sessions, IReadOnlyDictionary<string, LiveEmote> emotes)
                {
                    int focusIndex = sessionRows.IndexOf(FocusManager.GetFocusedElement() as Button);
                    foreach (var old in sessionRows) rows.Remove(old);
                    sessionRows.Clear(); sessionList.Children.Clear();
                    var followed = sessions.Where(item => item.Followed).ToList();
                    var others = sessions.Where(item => !item.Followed).ToList();
                    notice.Visibility = followed.Count == 0 && others.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    notice.Text = "还没有私信。可以在 UP 主主页点「私信」发起对话。";
                    // 未关注人消息 sits among the conversations by the time of
                    // its newest message, as in the official client.
                    Button othersRow = null;
                    DateTimeOffset othersTime = DateTimeOffset.MinValue;
                    if (others.Count > 0)
                    {
                        int othersUnread = others.Sum(item => item.Unread);
                        var latest = others.OrderByDescending(item => item.Time ?? DateTimeOffset.MinValue).First();
                        othersTime = latest.Time ?? DateTimeOffset.MinValue;
                        othersRow = MessageRow("", "未关注人消息" + (othersUnread > 0 ? "  ·  " + othersUnread + " 条未读" : ""),
                            RichMessageText(latest.Name + "：" + latest.LastText, emotes, 16, 1300, latest.LastEmotes), MessageTime(latest.Time),
                            () => { unfollowed = true; FinishTvPanel(true); });
                    }
                    void AddOthers()
                    {
                        if (othersRow == null) return;
                        sessionRows.Add(othersRow); rows.Add(othersRow); sessionList.Children.Add(othersRow);
                        othersRow = null;
                    }
                    foreach (var session in followed)
                    {
                        var entry = session;
                        if ((entry.Time ?? DateTimeOffset.MinValue) < othersTime) AddOthers();
                        var row = MessageRow(entry.AvatarUrl, entry.Name + (entry.Unread > 0 ? "  ·  " + entry.Unread + " 条未读" : ""),
                            RichMessageText(entry.LastText, emotes, 16, 1300, entry.LastEmotes), MessageTime(entry.Time),
                            () => { chosenSession = entry; FinishTvPanel(true); });
                        sessionRows.Add(row); rows.Add(row); sessionList.Children.Add(row);
                    }
                    AddOthers();
                    if (focusIndex >= 0 && sessionRows.Count > 0) FocusGamepadControl(sessionRows[Math.Min(focusIndex, sessionRows.Count - 1)]);
                }

                // Shows the remembered list at once, then the newest page (one
                // request) merged into it; the whole list is re-read only when
                // it is older than five minutes.
                async Task LoadSessionsAsync()
                {
                    try
                    {
                        var emotes = await MessageEmotesAsync();
                        if (owner.IsCancellationRequested) return;
                        var cached = _lastPrivateSessions;
                        bool stale = cached == null || DateTimeOffset.UtcNow - _lastPrivateSessionsAt > TimeSpan.FromMinutes(5);
                        if (cached != null) RenderSessions(cached, emotes);
                        var newest = await _api.GetPrivateSessionsAsync(owner.Token, true);
                        if (owner.IsCancellationRequested) return;
                        var merged = newest.Concat((cached ?? Array.Empty<PrivateSession>()).Where(old => !newest.Any(item => item.TalkerMid == old.TalkerMid)))
                            .OrderByDescending(item => item.Time ?? DateTimeOffset.MinValue).ToList();
                        _lastPrivateSessions = merged;
                        RenderSessions(merged, emotes);
                        if (!stale) return;
                        var all = await _api.GetPrivateSessionsAsync(owner.Token);
                        if (owner.IsCancellationRequested) return;
                        _lastPrivateSessions = all; _lastPrivateSessionsAt = DateTimeOffset.UtcNow;
                        RenderSessions(all, emotes);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { if (!owner.IsCancellationRequested && sessionRows.Count == 0) notice.Text = "私信读取失败：" + Friendly(ex); }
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
                    // Reuse the list the message page just read: reading it again at once triggers -509.
                    var source = _lastPrivateSessions ?? await _api.GetPrivateSessionsAsync(owner.Token);
                    var sessions = source.Where(item => !item.Followed).ToList();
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
            bool accepted = await ShowWidePanelAsync("未关注人消息 · " + ControlHints.Back, panel, rows, LoadAsync, owner);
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

            bool accepted = await ShowWidePanelAsync(title + ControlHints.MessageOpenBack, panel, rows, LoadAsync, owner);
            if (!accepted || chosen == null || _disposed) return false;
            if (chosen.Bvid.Length > 0)
            {
                LeaveLibraryForMessage();
                if (chosen.CommentRoot > 0 && chosen.CommentOid > 0) await OpenCommentFromMessageAsync(chosen.Bvid, chosen.CommentRoot);
                else await OpenVideoAsync(chosen.Bvid);
                return true;
            }
            if (chosen.UserMid > 0)
            {
                if (_libraryVisible) await OpenCreatorFromLibraryAsync(chosen.UserMid, chosen.UserName, chosen.AvatarUrl);
                else await OpenUserHomeAsync(new UserSearchItem { Mid = chosen.UserMid, Name = chosen.UserName, AvatarUrl = chosen.AvatarUrl });
                return true;
            }
            SetStatus("这条消息对应的内容暂时无法在客户端打开。");
            return false;
        }

        // The account page covers the player; hide it and come back to it
        // when the video closes, as for history items.
        private void LeaveLibraryForMessage()
        {
            if (!_libraryVisible) return;
            AccountLibrary.StopRequests();
            _libraryVisible = false;
            AccountLibrary.Visibility = Visibility.Collapsed;
            _videoReturnsToCreator = false;
            _videoReturnsToLibrary = true;
            _libraryPlaylist = null;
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

        // WeChat-like conversation: messages oldest → newest with the newest at
        // the bottom; ↑↓ select a message (↑ on the first one loads older
        // messages), A / X on a recent own message offers 撤回; an always-visible
        // input bar with 表情 (LB/RB switch packs) and 发送; new messages arrive
        // automatically.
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
            var emotes = await MessageEmotesAsync();
            IReadOnlyList<EmotePackage> packages = Array.Empty<EmotePackage>();
            try { packages = await _api.GetEmotePackagesAsync(); } catch (Exception) { }
            var outline = (Style)Application.Current.Resources["TvOutlineRowButtonStyle"];
            double height = Math.Max(480, Window.Current.Bounds.Height - 190);

            var root = new Grid { Height = height, RowSpacing = 10 };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            header.Children.Add(new AvatarView { Width = 52, Height = 52, Url = avatar ?? "" });
            var status = new TextBlock { FontSize = 15, Foreground = MessageSecondary, VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(new TextBlock { Text = name, FontSize = 24, FontWeight = FontWeights.SemiBold, Foreground = MessageText });
            title.Children.Add(status);
            header.Children.Add(title);
            root.Children.Add(header);

            var list = new StackPanel { Spacing = 6, Padding = new Thickness(0, 4, 0, 4) };
            var messagesScroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, IsTabStop = false,
                HorizontalScrollMode = ScrollMode.Disabled };
            Grid.SetRow(messagesScroll, 1); root.Children.Add(messagesScroll);
            // Keep the newest message in view when the area shrinks (emote
            // picker opened) or grows, if the list was at the bottom.
            messagesScroll.SizeChanged += (s, e) =>
            {
                double previousBottom = messagesScroll.VerticalOffset + e.PreviousSize.Height;
                if (previousBottom >= messagesScroll.ExtentHeight - 24)
                    messagesScroll.ChangeView(null, messagesScroll.ExtentHeight, null, true);
            };

            // Emote picker: one pack at a time, LB / RB switch packs.
            var emoteButtons = new List<Button>();
            int packIndex = 0;
            var packTitle = new TextBlock { FontSize = 15, Foreground = MessageSecondary };
            var emoteGrid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 72, ItemHeight = 72 };
            var emoteScroll = new ScrollViewer { Content = emoteGrid, MaxHeight = 220, IsTabStop = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Disabled };
            var emotePanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
            emotePanel.Children.Add(packTitle); emotePanel.Children.Add(emoteScroll);
            Grid.SetRow(emotePanel, 2); root.Children.Add(emotePanel);

            string draft = "";
            long lastSeq = -1;
            bool loading = false, hasOlder = false, loadingOlder = false;
            var messages = new List<PrivateMessage>();
            var messageButtons = new List<Button>();
            PrivateMessage actionTarget = null;
            List<Button> rows = new List<Button>();
            var owner = new CancellationTokenSource();
            Button[] barRow = null;
            var actionCell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Visibility = Visibility.Collapsed };
            var actionButtons = new List<Button>();

            var inputCell = new Grid { ColumnSpacing = 10 };
            inputCell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            inputCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            inputCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var inputLabel = new TextBlock { FontSize = 20, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var editorHost = new Grid();
            Button input = null, emoteToggle = null, send = null;
            input = CreateTvPanelRow("", () => { var _ = ComposeAsync(); });
            emoteToggle = CreateTvPanelRow("", ToggleEmotes);
            send = CreateTvPanelRow("", () => { var _ = SendAsync(draft); });
            foreach (var button in new[] { input, emoteToggle, send }) { button.Style = outline; button.MinHeight = 60; }
            input.Content = inputLabel;
            emoteToggle.Content = new FontIcon { Glyph = "\uE76E", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 26 };
            send.Content = new TextBlock { Text = "发送", FontSize = 20 };
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(emoteToggle, "表情");
            editorHost.Children.Add(input);
            inputCell.Children.Add(editorHost);
            Grid.SetColumn(emoteToggle, 1); inputCell.Children.Add(emoteToggle);
            Grid.SetColumn(send, 2); inputCell.Children.Add(send);
            Grid.SetRow(inputCell, 3); root.Children.Add(inputCell);
            barRow = new[] { input, emoteToggle, send };

            // X on a message: actions replace the input row until chosen or cancelled.
            Grid.SetRow(actionCell, 3); root.Children.Add(actionCell);

            void RebuildRows()
            {
                rows.Clear();
                if (actionCell.Visibility == Visibility.Visible) rows.AddRange(actionButtons); else rows.AddRange(barRow);
                rows.AddRange(messageButtons);
                if (emotePanel.Visibility == Visibility.Visible) rows.AddRange(emoteButtons);
            }

            void UpdateDraft()
            {
                inputLabel.Text = draft.Length > 0 ? draft : ControlHints.MessageInput;
                inputLabel.Opacity = draft.Length > 0 ? 1 : 0.6;
            }
            UpdateDraft();

            void ShowPack(int index)
            {
                if (packages.Count == 0) return;
                packIndex = (index % packages.Count + packages.Count) % packages.Count;
                var pack = packages[packIndex];
                packTitle.Text = pack.Name + "  ·  " + (packIndex + 1) + " / " + packages.Count + ControlHints.StickerSwitch;
                emoteButtons.Clear(); emoteGrid.Children.Clear();
                foreach (var emote in pack.Emotes.Take(300))
                {
                    var entry = emote;
                    var button = CreateTvPanelRow("", () => { draft = (draft + entry.Text); if (draft.Length > 500) draft = draft.Substring(0, 500); UpdateDraft(); });
                    button.Style = outline; button.Width = 66; button.Height = 66; button.Padding = new Thickness(6);
                    button.HorizontalContentAlignment = HorizontalAlignment.Center;
                    button.Content = new Image { Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(new Uri(entry.ImageUrl)) { DecodePixelWidth = 96 }, Width = 48, Height = 48 };
                    Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, entry.Text);
                    button.GotFocus += (s, e) => button.StartBringIntoView();
                    emoteButtons.Add(button); emoteGrid.Children.Add(button);
                }
                emoteScroll.ChangeView(null, 0, null, true);
                RebuildRows();
            }

            void ToggleEmotes()
            {
                bool show = emotePanel.Visibility != Visibility.Visible;
                if (show && packages.Count == 0) { status.Text = "表情面板为空，或暂时无法读取。"; return; }
                emotePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                if (show) ShowPack(packIndex); else RebuildRows();
                if (show && emoteButtons.Count > 0) FocusGamepadControl(emoteButtons[0]);
                else FocusGamepadControl(emoteToggle);
            }

            Button MessageButton(PrivateMessage message)
            {
                bool mine = message.SenderMid == me;
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                var bubble = new StackPanel { Spacing = 4 };
                bubble.Children.Add(new TextBlock { Text = MessageTime(message.Time), FontSize = 13, Foreground = MessageSecondary });
                if (message.ImageUrl.Length > 0)
                    bubble.Children.Add(new Image { Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(new Uri(message.ImageUrl)) { DecodePixelHeight = 840 },
                        MaxWidth = 640, MaxHeight = 420, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left });
                else bubble.Children.Add(RichMessageText(message.Text, emotes, 19, 860, message.Emotes));
                var border = new Border
                {
                    Background = AppTheme.Brush(mine ? Color.FromArgb(90, 251, 114, 153) : Color.FromArgb(40, 255, 255, 255)),
                    CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 10, 16, 12), MaxWidth = 900, Child = bubble
                };
                var face = new AvatarView { Width = 44, Height = 44, VerticalAlignment = VerticalAlignment.Top, Url = mine ? myAvatar : avatar ?? "" };
                if (mine) { line.Children.Add(border); line.Children.Add(face); }
                else { line.Children.Add(face); line.Children.Add(border); }
                var button = CreateTvPanelRow("", () => ShowActions(message));
                button.Style = outline; button.Background = new SolidColorBrush(Colors.Transparent); button.Padding = new Thickness(6);
                button.HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                button.Content = line;
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, (mine ? "我：" : name + "：") + message.Text);
                button.GotFocus += (s, e) => button.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                return button;
            }

            void Render(bool scrollToBottom)
            {
                var focusedMessage = messageButtons.IndexOf(FocusManager.GetFocusedElement() as Button);
                long focusedSeq = focusedMessage >= 0 && focusedMessage < messages.Count ? messages[focusedMessage].SequenceNo : -1;
                list.Children.Clear(); messageButtons.Clear();
                if (hasOlder) list.Children.Add(new TextBlock { Text = "在第一条消息上按 ↑ 加载更早的消息", FontSize = 14, Foreground = MessageSecondary, HorizontalAlignment = HorizontalAlignment.Center });
                foreach (var message in messages) { var button = MessageButton(message); messageButtons.Add(button); list.Children.Add(button); }
                RebuildRows();
                if (focusedSeq >= 0)
                {
                    int again = messages.FindIndex(item => item.SequenceNo == focusedSeq);
                    if (again >= 0) FocusGamepadControl(messageButtons[again]);
                }
                if (scrollToBottom)
                {
                    messagesScroll.UpdateLayout();
                    messagesScroll.ChangeView(null, messagesScroll.ScrollableHeight, null, true);
                }
            }

            async Task LoadAsync(bool silent)
            {
                if (loading || owner.IsCancellationRequested) return;
                loading = true;
                if (!silent) status.Text = "正在读取对话…";
                try
                {
                    var page = await _api.GetPrivateMessagePageAsync(mid, 0, owner.Token);
                    if (owner.IsCancellationRequested) return;
                    long newest = page.Messages.Count > 0 ? page.Messages.Max(item => item.SequenceNo) : 0;
                    if (newest == lastSeq) { if (!silent) status.Text = ""; return; }
                    bool first = lastSeq < 0;
                    lastSeq = newest;
                    if (first) { messages = page.Messages.ToList(); hasOlder = page.HasMore; }
                    else
                    {
                        // Keep the older pages already loaded; replace the newest page.
                        long oldestNew = page.Messages.Count > 0 ? page.Messages.Min(item => item.SequenceNo) : long.MaxValue;
                        messages = messages.Where(item => item.SequenceNo < oldestNew).Concat(page.Messages).ToList();
                    }
                    bool atInput = Array.IndexOf(barRow, FocusManager.GetFocusedElement() as Button) >= 0 || first;
                    Render(atInput);
                    status.Text = messages.Count == 0 ? "还没有消息，打个招呼吧。" : ControlHints.MessageRecall;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested && !silent) status.Text = "对话读取失败：" + Friendly(ex); }
                finally { loading = false; }
            }

            async Task LoadOlderAsync()
            {
                if (loadingOlder || !hasOlder || messages.Count == 0 || owner.IsCancellationRequested) return;
                loadingOlder = true; status.Text = "正在加载更早的消息…";
                long anchor = messages[0].SequenceNo;
                try
                {
                    var page = await _api.GetPrivateMessagePageAsync(mid, anchor, owner.Token);
                    if (owner.IsCancellationRequested) return;
                    var older = page.Messages.Where(item => item.SequenceNo < anchor).ToList();
                    hasOlder = page.HasMore && older.Count > 0;
                    messages = older.Concat(messages).ToList();
                    Render(false);
                    int keep = messages.FindIndex(item => item.SequenceNo == anchor);
                    if (keep > 0) FocusGamepadControl(messageButtons[keep - 1]);
                    status.Text = older.Count == 0 ? "没有更早的消息了。" : "已加载 " + older.Count + " 条更早的消息";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) status.Text = "加载失败：" + Friendly(ex); }
                finally { loadingOlder = false; }
            }

            async Task SendAsync(string text)
            {
                text = (text ?? "").Trim();
                if (text.Length == 0) { FocusGamepadControl(input); return; }
                status.Text = "正在发送…";
                try
                {
                    await _api.SendPrivateMessageAsync(mid, text, owner.Token);
                    draft = ""; UpdateDraft(); status.Text = "";
                    await LoadAsync(true);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) status.Text = "发送失败：" + Friendly(ex); }
            }

            async Task ComposeAsync()
            {
                if (_activeInlineTextInput != null) return;
                var editor = new TextBox { Text = draft, PlaceholderText = "给 " + name + " 发私信", MaxLength = 500, FontSize = 20, MinHeight = 60,
                    Padding = new Thickness(18, 14, 18, 10), AcceptsReturn = false, IsSpellCheckEnabled = false };
                editorHost.Children.Add(editor); input.Visibility = Visibility.Collapsed;
                bool submitted;
                try { submitted = await ShowInlineTextInputAsync(editor, true); }
                finally { editorHost.Children.Remove(editor); input.Visibility = Visibility.Visible; }
                draft = editor.Text ?? ""; UpdateDraft();
                if (IsTvPanelOpen) FocusGamepadControl(input);
                if (submitted && draft.Trim().Length > 0 && !owner.IsCancellationRequested) await SendAsync(draft);
            }

            void HideActions(bool focusMessage)
            {
                actionCell.Visibility = Visibility.Collapsed; inputCell.Visibility = Visibility.Visible;
                RebuildRows();
                int index = actionTarget == null ? -1 : messages.IndexOf(actionTarget);
                FocusGamepadControl(focusMessage && index >= 0 ? messageButtons[index] : input);
                actionTarget = null;
            }

            void ShowActions(PrivateMessage message)
            {
                bool mine = message.SenderMid == me;
                bool recent = message.Time.HasValue && DateTimeOffset.UtcNow - message.Time.Value < TimeSpan.FromMinutes(2);
                // Only a recall is offered; nothing here deletes the conversation.
                if (!mine || !recent || message.MessageKey.Length == 0)
                {
                    status.Text = mine ? "只能撤回 2 分钟内自己发的消息。" : "对方的消息不能撤回。";
                    return;
                }
                actionTarget = message;
                actionCell.Children.Clear(); actionButtons.Clear();
                void Action(string label, Action run)
                {
                    var button = CreateTvPanelRow("", run);
                    button.Style = outline; button.MinHeight = 60; button.HorizontalAlignment = HorizontalAlignment.Left;
                    button.Content = new TextBlock { Text = label, FontSize = 20 };
                    actionButtons.Add(button); actionCell.Children.Add(button);
                }
                Action("撤回这条消息", () => { var _ = RecallAsync(message); });
                Action("取消", () => HideActions(true));
                actionCell.Visibility = Visibility.Visible; inputCell.Visibility = Visibility.Collapsed;
                status.Text = "";
                RebuildRows();
                FocusGamepadControl(actionButtons[0]);
            }

            async Task RecallAsync(PrivateMessage message)
            {
                status.Text = "正在撤回…";
                try
                {
                    await _api.RecallPrivateMessageAsync(mid, message.MessageKey, owner.Token);
                    HideActions(false);
                    lastSeq = -2; messages.Clear();
                    await LoadAsync(true);
                    status.Text = "已撤回。";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) status.Text = "撤回失败：" + Friendly(ex); }
            }

            _tvPanelKeyHandler = (key, repeat) =>
            {
                var focused = FocusManager.GetFocusedElement() as Button;
                if (key == VirtualKey.GamepadX)
                {
                    int index = messageButtons.IndexOf(focused);
                    if (index >= 0 && !repeat) ShowActions(messages[index]);
                    return index >= 0;
                }
                if (emotePanel.Visibility == Visibility.Visible && (key == VirtualKey.GamepadLeftShoulder || key == VirtualKey.GamepadRightShoulder))
                {
                    if (!repeat)
                    {
                        bool inPicker = emoteButtons.Contains(focused);
                        ShowPack(packIndex + (key == VirtualKey.GamepadRightShoulder ? 1 : -1));
                        if (inPicker && emoteButtons.Count > 0) FocusGamepadControl(emoteButtons[0]);
                    }
                    return true;
                }
                return false;
            };

            const int EmoteColumns = 24;
            _tvPanelGridNavigation = (direction, focused) =>
            {
                int bar = Array.IndexOf(barRow, focused);
                int action = actionButtons.IndexOf(focused);
                int message = messageButtons.IndexOf(focused);
                int emote = emoteButtons.IndexOf(focused);
                int columns = Math.Max(1, Math.Min(EmoteColumns, (int)Math.Floor(Math.Max(72, emoteGrid.ActualWidth) / 72)));
                Button target = null;
                if (action >= 0)
                {
                    if (direction == PlayerDirection.Left) target = actionButtons[Math.Max(0, action - 1)];
                    else if (direction == PlayerDirection.Right) target = actionButtons[Math.Min(actionButtons.Count - 1, action + 1)];
                    else if (direction == PlayerDirection.Up) { HideActions(true); return true; }
                }
                else if (bar >= 0)
                {
                    if (direction == PlayerDirection.Left) target = barRow[Math.Max(0, bar - 1)];
                    else if (direction == PlayerDirection.Right) target = barRow[Math.Min(2, bar + 1)];
                    else if (direction == PlayerDirection.Up)
                        target = emotePanel.Visibility == Visibility.Visible && emoteButtons.Count > 0
                            ? emoteButtons[Math.Max(0, emoteButtons.Count - columns)] : messageButtons.LastOrDefault();
                }
                else if (emote >= 0)
                {
                    if (direction == PlayerDirection.Left) target = emoteButtons[Math.Max(0, emote - 1)];
                    else if (direction == PlayerDirection.Right) target = emoteButtons[Math.Min(emoteButtons.Count - 1, emote + 1)];
                    else if (direction == PlayerDirection.Up) target = emote - columns >= 0 ? emoteButtons[emote - columns] : messageButtons.LastOrDefault();
                    else target = emote + columns < emoteButtons.Count ? emoteButtons[emote + columns] : emoteToggle;
                }
                else if (message >= 0)
                {
                    if (direction == PlayerDirection.Up)
                    {
                        if (message > 0) target = messageButtons[message - 1];
                        else { var _ = LoadOlderAsync(); messagesScroll.ChangeView(null, 0, null, false); }
                    }
                    else if (direction == PlayerDirection.Down)
                        target = message + 1 < messageButtons.Count ? messageButtons[message + 1]
                            : emotePanel.Visibility == Visibility.Visible && emoteButtons.Count > 0 ? emoteButtons[0]
                            : actionCell.Visibility == Visibility.Visible ? actionButtons[0] : input;
                }
                else target = actionCell.Visibility == Visibility.Visible ? actionButtons[0] : input;
                if (target != null) FocusGamepadControl(target);
                return true;
            };

            var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            poll.Tick += (s, e) => { if (_activeInlineTextInput == null && actionTarget == null) { var _ = LoadAsync(true); } };
            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN; TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            _tvPanelScrollsContent = true; _tvPanelScrollTarget = messagesScroll;
            RebuildRows();
            try
            {
                var shown = ShowTvPanelAsync("私信 · " + ControlHints.Back, root, rows, input);
                await LoadAsync(false);
                poll.Start();
                await shown;
            }
            finally
            {
                poll.Stop();
                owner.Cancel(); owner.Dispose();
                _tvPanelGridNavigation = null; _tvPanelKeyHandler = null;
                _tvPanelScrollsContent = false; _tvPanelScrollTarget = null;
                TvPanelBox.Width = width; TvPanelBox.HorizontalAlignment = alignment;
            }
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
