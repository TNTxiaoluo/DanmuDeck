using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    // 消息: replies, likes, new followers and private messages; sharing a
    // video to a private-message contact; messaging a creator.
    public sealed partial class MainPage
    {
        private MessageUnread _messageUnread;
        private DateTimeOffset _messageUnreadCheckedAt = DateTimeOffset.MinValue;
        private static readonly SolidColorBrush MessageText = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF7));

        private async Task RefreshMessageUnreadAsync(bool force = false)
        {
            if (_disposed || !_api.IsLoggedIn) { _messageUnread = null; UpdateMessagesButton(); return; }
            if (!force && DateTimeOffset.UtcNow - _messageUnreadCheckedAt < TimeSpan.FromMinutes(1)) return;
            _messageUnreadCheckedAt = DateTimeOffset.UtcNow;
            try { _messageUnread = await _api.GetMessageUnreadAsync(); }
            catch (Exception) { /* The button still opens the message centre. */ }
            UpdateMessagesButton();
        }

        private void UpdateMessagesButton()
        {
            int total = _api.IsLoggedIn ? _messageUnread?.Total ?? 0 : 0;
            HomeMessagesButton.Content = total > 0 ? "消息 " + (total > 99 ? "99+" : total.ToString(CultureInfo.InvariantCulture)) : "消息";
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(HomeMessagesButton, total > 0 ? "消息，" + total + " 条未读" : "消息");
        }

        private async void HomeMessages_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            try { await ShowMessagesAsync(); }
            catch (Exception ex) { if (!_disposed) SetStatus("消息未能打开：" + Friendly(ex)); }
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
                int choice = 0;
                var panel = new StackPanel { Spacing = 8 };
                var rows = new List<Button>();
                void Entry(int value, string label, int count)
                {
                    var row = CreateTvPanelRow(label + (count > 0 ? "（" + count + " 条未读）" : ""), () => { choice = value; FinishTvPanel(true); });
                    row.HorizontalAlignment = HorizontalAlignment.Stretch;
                    rows.Add(row); panel.Children.Add(row);
                }
                Entry(1, "回复我的", unread.Replies);
                Entry(2, "收到的赞", unread.Likes);
                Entry(3, "新增关注", 0);
                Entry(4, "私信", unread.PrivateMessages);
                if (!await ShowTvPanelAsync("消息", panel, rows, rows[0]) || choice == 0 || _disposed) return;
                bool leave = choice == 4 ? await ShowPrivateSessionsAsync() : await ShowMessageFeedAsync(choice);
                if (leave) return;
            }
        }

        // Returns true when the user opened a video or a profile from the list.
        private async Task<bool> ShowMessageFeedAsync(int kind)
        {
            string title = kind == 1 ? "回复我的" : kind == 2 ? "收到的赞" : "新增关注";
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            var notice = new TextBlock { Text = "正在读取…", FontSize = 16, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Foreground = MessageText };
            panel.Children.Add(notice);
            MessageFeedItem chosen = null;
            Button more = null;
            long cursorId = 0, cursorTime = 0; int page = 1;
            var owner = new CancellationTokenSource();

            async Task LoadAsync()
            {
                if (more != null) { panel.Children.Remove(more); rows.Remove(more); more = null; }
                try
                {
                    var result = kind == 1 ? await _api.GetReplyMessagesAsync(cursorId, cursorTime, owner.Token)
                        : kind == 2 ? await _api.GetLikeMessagesAsync(cursorId, cursorTime, owner.Token)
                        : await _api.GetNewFollowersAsync(page, owner.Token);
                    if (owner.IsCancellationRequested) return;
                    panel.Children.Remove(notice);
                    foreach (var item in result.Items)
                    {
                        var entry = item;
                        string time = entry.Time.HasValue ? entry.Time.Value.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture) : "";
                        string text = kind == 1 ? entry.UserName + "：" + entry.Text : entry.Text;
                        string detail = string.Join(" · ", new[] { entry.Context, time }.Where(part => !string.IsNullOrWhiteSpace(part)));
                        var row = CreateTvPanelRow(text + (detail.Length > 0 ? "\n" + detail : ""), () => { chosen = entry; FinishTvPanel(true); }, wrap: true);
                        row.HorizontalAlignment = HorizontalAlignment.Stretch;
                        rows.Add(row); panel.Children.Add(row);
                    }
                    if (rows.Count == 0) { notice.Text = "这里还没有消息。"; panel.Children.Add(notice); }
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
                catch (Exception ex) { if (!owner.IsCancellationRequested) notice.Text = title + "读取失败：" + Friendly(ex); }
            }

            var shown = ShowTvPanelAsync(title + " · A 打开 · B 返回", panel, rows);
            _ = LoadAsync();
            bool accepted;
            try { accepted = await shown; }
            finally { owner.Cancel(); owner.Dispose(); }
            if (!accepted || chosen == null || _disposed) return false;
            if (chosen.Bvid.Length > 0) { await OpenVideoAsync(chosen.Bvid); return true; }
            if (chosen.UserMid > 0)
            {
                await OpenUserHomeAsync(new UserSearchItem { Mid = chosen.UserMid, Name = chosen.UserName });
                return true;
            }
            return false;
        }

        private async Task<bool> ShowPrivateSessionsAsync()
        {
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            var notice = new TextBlock { Text = "正在读取私信…", FontSize = 16, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Foreground = MessageText };
            panel.Children.Add(notice);
            PrivateSession chosen = null;
            var owner = new CancellationTokenSource();
            async Task LoadAsync()
            {
                try
                {
                    var sessions = await _api.GetPrivateSessionsAsync(owner.Token);
                    if (owner.IsCancellationRequested) return;
                    if (sessions.Count == 0) { notice.Text = "还没有私信。可以在 UP 主主页点「私信」发起对话。"; return; }
                    panel.Children.Remove(notice);
                    foreach (var session in sessions)
                    {
                        var entry = session;
                        string time = entry.Time.HasValue ? entry.Time.Value.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture) : "";
                        var row = CreateTvPanelRow(entry.Name + (entry.Unread > 0 ? "（" + entry.Unread + " 条未读）" : "")
                            + "\n" + entry.LastText + (time.Length > 0 ? " · " + time : ""), () => { chosen = entry; FinishTvPanel(true); }, wrap: true);
                        row.HorizontalAlignment = HorizontalAlignment.Stretch;
                        rows.Add(row); panel.Children.Add(row);
                    }
                    FocusGamepadControl(rows[0]);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) notice.Text = "私信读取失败：" + Friendly(ex); }
            }
            var shown = ShowTvPanelAsync("私信 · A 打开对话 · B 返回", panel, rows);
            _ = LoadAsync();
            bool accepted;
            try { accepted = await shown; }
            finally { owner.Cancel(); owner.Dispose(); }
            if (!accepted || chosen == null || _disposed) return false;
            await ShowConversationAsync(chosen.TalkerMid, chosen.Name);
            return false;
        }

        private async Task ShowConversationAsync(long mid, string name)
        {
            if (_disposed || _dialogOpen || mid <= 0 || !await EnsureMessageLoginAsync()) return;
            if (mid == (_api.CurrentUser?.Mid ?? 0)) { SetStatus("不能给自己发私信。"); return; }
            if (string.IsNullOrWhiteSpace(name))
            {
                try { var names = await _api.GetUserNamesAsync(new[] { mid }); string found; name = names.TryGetValue(mid, out found) ? found : "UID " + mid; }
                catch (Exception) { name = "UID " + mid; }
            }
            long me = _api.CurrentUser?.Mid ?? 0;
            var panel = new StackPanel { Spacing = 10 };
            var rows = new List<Button>();
            var editorCell = new Grid();
            var status = new TextBlock { FontSize = 15, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Foreground = MessageText };
            var list = new StackPanel { Spacing = 10, Margin = new Thickness(0, 8, 0, 0) };
            var owner = new CancellationTokenSource();
            Button send = null;
            send = CreateTvPanelRow("发送消息", () => { var _ = ComposeAsync(); });
            var refresh = CreateTvPanelRow("刷新", () => { var _ = LoadAsync(); });
            foreach (var row in new[] { send, refresh }) { row.HorizontalAlignment = HorizontalAlignment.Stretch; rows.Add(row); }
            editorCell.Children.Add(send);
            panel.Children.Add(editorCell); panel.Children.Add(refresh);
            panel.Children.Add(status); panel.Children.Add(list);

            async Task LoadAsync()
            {
                status.Text = "正在读取对话…";
                try
                {
                    var messages = await _api.GetPrivateMessagesAsync(mid, owner.Token);
                    if (owner.IsCancellationRequested) return;
                    list.Children.Clear();
                    // Newest first, directly under the buttons.
                    foreach (var message in messages.AsEnumerable().Reverse())
                    {
                        bool mine = message.SenderMid == me;
                        string time = message.Time.HasValue ? message.Time.Value.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture) : "";
                        list.Children.Add(new Border
                        {
                            Background = new SolidColorBrush(mine ? Color.FromArgb(70, 251, 114, 153) : Color.FromArgb(40, 255, 255, 255)),
                            CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 10, 16, 10),
                            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left, MaxWidth = 900,
                            Child = new TextBlock { Text = (mine ? "我" : name) + (time.Length > 0 ? " · " + time : "") + "\n" + message.Text,
                                FontSize = 18, TextWrapping = TextWrapping.Wrap, Foreground = MessageText }
                        });
                    }
                    status.Text = messages.Count == 0 ? "还没有消息，选「发送消息」开始对话。" : "↑↓ 在按钮之间移动，右摇杆滚动消息。";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!owner.IsCancellationRequested) status.Text = "对话读取失败：" + Friendly(ex); }
            }

            async Task ComposeAsync()
            {
                if (_activeInlineTextInput != null) return;
                var editor = new TextBox { PlaceholderText = "给 " + name + " 发私信", MaxLength = 500, FontSize = 20, MinHeight = 56,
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

            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN; TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            _tvPanelScrollsContent = true;
            try
            {
                var shown = ShowTvPanelAsync("私信 · " + name, panel, rows, send);
                _ = LoadAsync();
                await shown;
            }
            finally
            {
                owner.Cancel(); owner.Dispose();
                _tvPanelScrollsContent = false;
                TvPanelBox.Width = width; TvPanelBox.HorizontalAlignment = alignment;
            }
        }

        // 分享: send the current video to a private-message contact.
        private async Task SharePausedVideoAsync()
        {
            var video = _video;
            if (_disposed || _dialogOpen || video == null || string.IsNullOrEmpty(video.Bvid)) return;
            if (!_api.IsLoggedIn) { PausedRecommendationNotice.Text = "分享给私信联系人需要先登录。"; return; }
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            var notice = new TextBlock { Text = "正在读取最近的私信联系人…", FontSize = 16, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Foreground = MessageText };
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
                    foreach (var session in sessions.Take(30))
                    {
                        var entry = session;
                        var row = CreateTvPanelRow(entry.Name, () => { chosen = entry; FinishTvPanel(true); });
                        row.HorizontalAlignment = HorizontalAlignment.Stretch;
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
