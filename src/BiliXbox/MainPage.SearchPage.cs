using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        // Set while a two-column TV panel (the search page) owns direction keys.
        private Func<PlayerDirection, Button, bool> _tvPanelGridNavigation;
        private CancellationTokenSource _searchPageCts;

        // Search opens a full-screen page: the search bar on top, trending
        // searches on the left and this device's recent searches on the right.
        // Choosing the bar opens the native keyboard inside the page.
        private async Task ShowSearchPageAsync()
        {
            if (_disposed || _dialogOpen) return;
            string chosen = null;
            var rows = new List<Button>();
            var trending = new List<Button>();
            var recent = new List<Button>();
            var suggest = new List<Button>();
            var suggestWords = new List<string>();
            var suggestPanel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 20, 0, 0), Visibility = Visibility.Collapsed };
            Grid columns = null;
            var suggestCts = new CancellationTokenSource();
            int suggestVersion = 0;
            int lastColumn = 0;

            const string placeholder = "搜索视频、动漫、影视或用户，支持 BV 号 / 视频链接";
            string current = _feedNavigation.IsSearch ? SearchInput.Text?.Trim() ?? "" : "";
            // The bar shows a real search glyph (the row style's text font has
            // none) and opens the native keyboard on an editor inside this page,
            // so the page stays visible while typing.
            var barLabel = new TextBlock { Text = current.Length > 0 ? current : placeholder, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis };
            var barContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            barContent.Children.Add(new FontIcon { Glyph = "", FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 20 });
            barContent.Children.Add(barLabel);
            var barCell = new Grid();
            Button bar = null;
            bar = CreateTvPanelRow("", () => { var _ = EditSearchAsync(); });
            bar.Content = barContent;
            bar.HorizontalAlignment = HorizontalAlignment.Stretch;
            bar.HorizontalContentAlignment = HorizontalAlignment.Left;
            bar.FontSize = 20;
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(bar, "搜索");
            barCell.Children.Add(bar);
            rows.Add(bar);

            async Task EditSearchAsync()
            {
                if (_activeInlineTextInput != null) return;
                var editor = new TextBox { Text = current, PlaceholderText = placeholder, MaxLength = 200, FontSize = 20,
                    MinHeight = 56, Padding = new Thickness(18, 12, 18, 10), IsSpellCheckEnabled = false };
                barCell.Children.Add(editor);
                bar.Visibility = Visibility.Collapsed;
                // Suggestions follow the text while the keyboard is open.
                TextChangedEventHandler changed = (s, e) => RequestSuggestions(editor.Text);
                editor.TextChanged += changed;
                bool submitted = false;
                try { submitted = await ShowInlineTextInputAsync(editor, true); }
                finally
                {
                    editor.TextChanged -= changed;
                    barCell.Children.Remove(editor);
                    bar.Visibility = Visibility.Visible;
                }
                string text = editor.Text?.Trim() ?? "";
                if (text.Length > 0) { current = text; barLabel.Text = text; }
                if (submitted && text.Length > 0 && IsTvPanelOpen) { chosen = text; FinishTvPanel(true); }
                else if (IsTvPanelOpen) { RequestSuggestions(text); FocusGamepadControl(bar); }
            }

            void ShowSuggestions(IReadOnlyList<string> words)
            {
                var shown = (words ?? new string[0]).Take(8).ToList();
                // A late reply for the same text must not rebuild the rows the
                // user is moving through: removing the focused row drops focus
                // onto the recommendations behind the list.
                if (shown.SequenceEqual(suggestWords)) return;
                var focused = Windows.UI.Xaml.Input.FocusManager.GetFocusedElement() as Button;
                int focusedAt = focused == null ? -1 : suggest.IndexOf(focused);
                bool inColumns = focused != null && (trending.Contains(focused) || recent.Contains(focused));
                suggestWords.Clear();
                suggestWords.AddRange(shown);
                // Existing rows are relabelled in place; only surplus rows go.
                // A new list never removes the row that holds focus.
                while (suggest.Count > shown.Count)
                {
                    var extra = suggest[suggest.Count - 1];
                    suggest.RemoveAt(suggest.Count - 1); rows.Remove(extra); suggestPanel.Children.Remove(extra);
                }
                for (int i = 0; i < shown.Count; i++)
                {
                    if (i < suggest.Count) { suggest[i].Content = shown[i]; continue; }
                    var button = SuggestionRow(shown[i]);
                    suggest.Add(button); rows.Add(button); suggestPanel.Children.Add(button);
                }
                bool any = shown.Count > 0;
                if (any && suggestPanel.Children.Count == suggest.Count) suggestPanel.Children.Insert(0, Header("搜索建议"));
                suggestPanel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                if (columns != null) columns.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
                if (!IsTvPanelOpen) return;
                // Focus on a row that was just removed or hidden (a trailing
                // suggestion, or the trending/recent columns the list covers)
                // would fall back onto the page behind the panel.
                if (focusedAt >= suggest.Count) FocusPanelSoon(suggest.Count > 0 ? suggest[suggest.Count - 1] : bar);
                else if (inColumns && any) FocusPanelSoon(suggest[0]);
            }

            Button SuggestionRow(string word)
            {
                Button row = null;
                row = CreateTvPanelRow(word, () => Choose(row.Content as string ?? word));
                row.HorizontalAlignment = HorizontalAlignment.Stretch;
                return row;
            }

            // A row added in this pass may not accept focus until it is loaded.
            void FocusPanelSoon(Button target)
            {
                FocusGamepadControl(target);
                if (ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), target)) return;
                var _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
                {
                    if (!IsTvPanelOpen || ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), target)) return;
                    FocusGamepadControl(target);
                    if (!ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), target)) FocusGamepadControl(bar);
                });
            }

            async void RequestSuggestions(string text)
            {
                int version = ++suggestVersion;
                string term = (text ?? "").Trim();
                if (term.Length == 0) { ShowSuggestions(null); return; }
                try
                {
                    await Task.Delay(250, suggestCts.Token);
                    if (version != suggestVersion) return;
                    var words = await _api.GetSearchSuggestionsAsync(term, suggestCts.Token);
                    if (version == suggestVersion && !suggestCts.IsCancellationRequested && IsTvPanelOpen) ShowSuggestions(words);
                }
                catch (Exception) { /* Suggestions are optional; typing and searching continue. */ }
            }

            var trendingPanel = new StackPanel { Spacing = 8 };
            var recentPanel = new StackPanel { Spacing = 8 };
            var trendingNotice = Notice("正在读取 B 站热搜…");
            trendingPanel.Children.Add(Header("推荐搜索"));
            trendingPanel.Children.Add(trendingNotice);
            recentPanel.Children.Add(Header("最近搜索"));

            void Choose(string keyword) { chosen = keyword; FinishTvPanel(true); }
            Button Keyword(string text, string keyword)
            {
                var button = CreateTvPanelRow(text, () => Choose(keyword));
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                return button;
            }
            void BuildRecent()
            {
                foreach (var button in recent) rows.Remove(button);
                recent.Clear();
                while (recentPanel.Children.Count > 1) recentPanel.Children.RemoveAt(1);
                var history = SearchHistoryStore.Load();
                if (history.Count == 0) { recentPanel.Children.Add(Notice("还没有搜索记录。")); return; }
                foreach (var keyword in history) recent.Add(Keyword(keyword, keyword));
                var clear = CreateTvPanelRow("清空最近搜索", () =>
                {
                    SearchHistoryStore.Clear();
                    BuildRecent();
                    FocusGamepadControl(trending.Count > 0 ? trending[0] : bar);
                });
                clear.HorizontalAlignment = HorizontalAlignment.Stretch;
                clear.Opacity = 0.8;
                recent.Add(clear);
                foreach (var button in recent) { recentPanel.Children.Add(button); rows.Add(button); }
            }
            BuildRecent();

            columns = new Grid { ColumnSpacing = 40, Margin = new Thickness(0, 24, 0, 0) };
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(recentPanel, 1);
            columns.Children.Add(trendingPanel);
            columns.Children.Add(recentPanel);
            var content = new StackPanel();
            content.Children.Add(barCell);
            content.Children.Add(suggestPanel);
            content.Children.Add(columns);

            _tvPanelGridNavigation = (direction, focused) =>
            {
                bool suggesting = suggest.Count > 0 && suggestPanel.Visibility == Visibility.Visible;
                if (focused != TvPanelCloseButton && (focused == null || !rows.Contains(focused)))
                {
                    // Focus left the panel (e.g. its row was removed): bring it
                    // back instead of leaving the direction keys dead.
                    FocusGamepadControl(suggesting && direction == PlayerDirection.Down ? suggest[0] : bar);
                    return true;
                }
                if (suggest.Count > 0 && suggestPanel.Visibility == Visibility.Visible
                    && (focused == bar || suggest.Contains(focused)))
                {
                    int at = suggest.IndexOf(focused);
                    Button next = null;
                    if (direction == PlayerDirection.Down) next = at < 0 ? suggest[0] : suggest[Math.Min(suggest.Count - 1, at + 1)];
                    else if (direction == PlayerDirection.Up) next = at <= 0 ? (at < 0 ? TvPanelCloseButton : bar) : suggest[at - 1];
                    if (next != null) FocusGamepadControl(next);
                    return true;
                }
                var lists = new[] { trending, recent };
                int column = trending.Contains(focused) ? 0 : recent.Contains(focused) ? 1 : -1;
                Button target = null;
                if (column < 0)
                {
                    if (direction == PlayerDirection.Down)
                    {
                        if (focused == TvPanelCloseButton) target = bar;
                        else if (focused == bar) target = lists[lastColumn].FirstOrDefault() ?? lists[1 - lastColumn].FirstOrDefault();
                    }
                    else if (direction == PlayerDirection.Up && focused == bar) target = TvPanelCloseButton;
                }
                else
                {
                    var list = lists[column];
                    int index = list.IndexOf(focused);
                    lastColumn = column;
                    if (direction == PlayerDirection.Up) target = index == 0 ? bar : list[index - 1];
                    else if (direction == PlayerDirection.Down) target = list[Math.Min(list.Count - 1, index + 1)];
                    else
                    {
                        var other = lists[1 - column];
                        if (other.Count > 0) { target = other[Math.Min(other.Count - 1, index)]; lastColumn = 1 - column; }
                    }
                }
                if (target != null) FocusGamepadControl(target);
                return true;
            };

            Cancel(ref _searchPageCts);
            var owner = _searchPageCts = new CancellationTokenSource();
            _ = LoadTrendingAsync();
            async Task LoadTrendingAsync()
            {
                try
                {
                    var words = await _api.GetTrendingSearchesAsync(10, owner.Token);
                    if (owner.IsCancellationRequested) return;
                    trendingPanel.Children.Remove(trendingNotice);
                    if (words.Count == 0) { trendingPanel.Children.Add(Notice("B 站暂未提供热搜。")); return; }
                    int rank = 0;
                    foreach (var word in words)
                    {
                        var button = Keyword((++rank).ToString() + "   " + word, word);
                        trending.Add(button); rows.Add(button); trendingPanel.Children.Add(button);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!owner.IsCancellationRequested) trendingNotice.Text = "热搜暂时无法读取：" + Friendly(ex);
                }
            }

            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN;
            TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            bool accepted;
            try { accepted = await ShowTvPanelAsync("搜索", content, rows, bar); }
            finally
            {
                _tvPanelGridNavigation = null;
                Cancel(ref _searchPageCts);
                Cancel(ref suggestCts);
                TvPanelBox.Width = width;
                TvPanelBox.HorizontalAlignment = alignment;
            }
            if (!accepted || _disposed) return;
            if (string.IsNullOrWhiteSpace(chosen)) return;
            SearchInput.Text = chosen;
            // A search started from this page lists videos; the results page
            // still offers the 用户 tab.
            _feedNavigation.SelectSearchMode(FeedSearchMode.Videos);
            await SearchAsync();

            TextBlock Header(string text) => new TextBlock { Text = text, FontSize = 20, FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF2, 0xF2, 0xF7)), Margin = new Thickness(0, 0, 0, 4) };
            TextBlock Notice(string text) => new TextBlock { Text = text, FontSize = 16, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
                Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF2, 0xF2, 0xF7)) };
        }
    }
}
