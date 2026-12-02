using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace BiliXbox
{
    // Video search sort/filters and the in-app 图文 reader.
    public sealed partial class MainPage
    {
        private VideoSearchFilter _videoSearchFilter = VideoSearchFilter.Default;
        private bool _tvPanelScrollsContent;
        private ScrollViewer _tvPanelScrollTarget;

        private static readonly KeyValuePair<string, string>[] SearchOrders =
        {
            new KeyValuePair<string, string>("totalrank", "综合排序"), new KeyValuePair<string, string>("pubdate", "最新发布"),
            new KeyValuePair<string, string>("click", "最多播放"), new KeyValuePair<string, string>("dm", "最多弹幕"),
            new KeyValuePair<string, string>("stow", "最多收藏"), new KeyValuePair<string, string>("scores", "最多评论")
        };
        private static readonly KeyValuePair<int, string>[] SearchPublished =
        {
            new KeyValuePair<int, string>(0, "不限时间"), new KeyValuePair<int, string>(1, "最近一天"),
            new KeyValuePair<int, string>(7, "最近一周"), new KeyValuePair<int, string>(182, "半年内")
        };
        private static readonly KeyValuePair<int, string>[] SearchDurations =
        {
            new KeyValuePair<int, string>(0, "全部时长"), new KeyValuePair<int, string>(1, "10 分钟以下"),
            new KeyValuePair<int, string>(2, "10–30 分钟"), new KeyValuePair<int, string>(3, "30–60 分钟"),
            new KeyValuePair<int, string>(4, "60 分钟以上")
        };

        private void UpdateSearchFilterButton(bool videos)
        {
            SearchFilterButton.Visibility = videos ? Visibility.Visible : Visibility.Collapsed;
            var filter = _videoSearchFilter;
            var parts = new List<string>();
            if (filter.Order != "totalrank") parts.Add(SearchOrders.First(item => item.Key == filter.Order).Value);
            if (filter.PublishedDays > 0) parts.Add(SearchPublished.First(item => item.Key == filter.PublishedDays).Value);
            if (filter.Duration > 0) parts.Add(SearchDurations.First(item => item.Key == filter.Duration).Value);
            SearchFilterLabel.Text = parts.Count == 0 ? "筛选" : string.Join(" · ", parts);
            bool on = parts.Count > 0;
            SearchFilterButton.Background = new SolidColorBrush(on ? Color.FromArgb(255, 251, 114, 153) : Color.FromArgb(255, 37, 41, 56));
            SearchFilterButton.Foreground = new SolidColorBrush(on ? Color.FromArgb(255, 17, 19, 29) : Colors.White);
        }

        private async Task ShowSearchFilterAsync()
        {
            if (_disposed || _dialogOpen || !_feedNavigation.IsSearch) return;
            var pending = _videoSearchFilter;
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            var updates = new List<Action>();

            // Each choice refreshes the results at once; the panel stays open
            // (it covers only the right side) and B closes it.
            void Apply(VideoSearchFilter next)
            {
                pending = next;
                foreach (var update in updates) update();
                if (pending.Key == _videoSearchFilter.Key) return;
                _videoSearchFilter = pending;
                UpdateSearchFilterButton(true);
                if (_feedNavigation.Mode != FeedSearchMode.Videos) return;
                _feedNavigation.Refresh();
                _ = LoadFeedAsync();
            }

            void Section(string title)
            {
                panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF7)), Margin = new Thickness(0, rows.Count == 0 ? 0 : 12, 0, 2) });
            }
            void Option(string label, Func<VideoSearchFilter, bool> selected, Func<VideoSearchFilter, VideoSearchFilter> apply)
            {
                Button row = null;
                row = CreateTvPanelRow(label, () => Apply(apply(pending)));
                row.HorizontalAlignment = HorizontalAlignment.Stretch;
                updates.Add(() => row.Content = (selected(pending) ? "✓  " : "     ") + label);
                panel.Children.Add(row); rows.Add(row);
            }

            Section("排序");
            foreach (var order in SearchOrders) { var key = order.Key; Option(order.Value, f => f.Order == key, f => f.With(order: key)); }
            Section("发布时间");
            foreach (var days in SearchPublished) { var key = days.Key; Option(days.Value, f => f.PublishedDays == key, f => f.With(publishedDays: key)); }
            Section("内容时长");
            foreach (var duration in SearchDurations) { var key = duration.Key; Option(duration.Value, f => f.Duration == key, f => f.With(duration: key)); }
            panel.Children.Add(new TextBlock { Text = "音画质量：B 站搜索接口没有提供这个筛选项，暂不支持。", FontSize = 14, Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF7)) });
            var reset = CreateTvPanelRow("恢复默认", () => Apply(VideoSearchFilter.Default));
            reset.HorizontalAlignment = HorizontalAlignment.Stretch; panel.Children.Add(reset); rows.Add(reset);
            foreach (var update in updates) update();

            await ShowTvPanelAsync("筛选与排序 · 选中即刷新 · B 关闭", panel, rows,
                rows.FirstOrDefault(row => row.Content as string != null && ((string)row.Content).StartsWith("✓")) ?? reset);
        }

        private async Task ShowArticleAsync(ArticleItem item)
        {
            if (_disposed || _dialogOpen || item == null || item.ArticleId <= 0) return;
            var body = new StackPanel { Spacing = 14, MaxWidth = 1040, HorizontalAlignment = HorizontalAlignment.Center };
            var light = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF7));
            var status = new TextBlock { Text = "正在读取图文…", FontSize = 18, Foreground = light, TextWrapping = TextWrapping.Wrap };
            body.Children.Add(new TextBlock { Text = item.Title, FontSize = 28, FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = light, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(status);
            var rows = new List<Button>();

            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN;
            TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            _tvPanelScrollsContent = true;
            // D-pad up/down scrolls the article; there is nothing to select.
            _tvPanelGridNavigation = (direction, focused) =>
            {
                if (direction == PlayerDirection.Up || direction == PlayerDirection.Down)
                    TvPanelScroll.ChangeView(null, Math.Max(0, TvPanelScroll.VerticalOffset + (direction == PlayerDirection.Down ? 320 : -320)), null, false);
                if (FocusManager.GetFocusedElement() != TvPanelCloseButton) FocusGamepadControl(TvPanelCloseButton);
                return true;
            };
            var owner = new CancellationTokenSource();
            try
            {
                var shown = ShowTvPanelAsync("图文 · ↑↓ / 右摇杆滚动 · B 返回", body, rows);
                try
                {
                    var article = await _api.GetArticleAsync(item.ArticleId, owner.Token);
                    if (!shown.IsCompleted)
                    {
                    body.Children.Remove(status);
                    string meta = string.Join(" · ", new[] { article.Author, article.Meta }.Where(text => !string.IsNullOrWhiteSpace(text)));
                    if (meta.Length > 0) body.Children.Insert(1, new TextBlock { Text = meta, FontSize = 16, Opacity = 0.7, Foreground = light });
                    int images = 0;
                    foreach (var block in article.Blocks)
                    {
                        if (block.ImageUrl.Length > 0)
                        {
                            if (++images > 120) continue;
                            body.Children.Add(new Image { Source = new BitmapImage(new Uri(block.ImageUrl)) { DecodePixelWidth = 1040 },
                                Stretch = Stretch.Uniform, MaxWidth = 1040, MaxHeight = 900, HorizontalAlignment = HorizontalAlignment.Center });
                        }
                        else body.Children.Add(new TextBlock { Text = block.Text, Foreground = light, TextWrapping = TextWrapping.Wrap,
                            FontSize = block.IsHeading ? 24 : 20, LineHeight = block.IsHeading ? 34 : 32,
                            FontWeight = block.IsHeading ? Windows.UI.Text.FontWeights.SemiBold : Windows.UI.Text.FontWeights.Normal });
                    }
                    if (article.Blocks.Count == 0) body.Children.Add(new TextBlock { Text = "这篇图文没有可显示的正文。", Foreground = light, FontSize = 18 });
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!shown.IsCompleted) status.Text = "图文读取失败：" + Friendly(ex); }
                await shown;
            }
            finally
            {
                owner.Cancel(); owner.Dispose();
                _tvPanelGridNavigation = null;
                _tvPanelScrollsContent = false;
                TvPanelBox.Width = width;
                TvPanelBox.HorizontalAlignment = alignment;
            }
        }
    }
}
