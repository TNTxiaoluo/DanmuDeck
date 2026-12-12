using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Services;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace BiliXbox.Controls
{
    // 个人中心 > 已保存的截图: a grid of the screenshots kept on this device.
    // A (or a click) opens one full screen; ←/→ move along its buttons. Delete
    // and 全部删除 ask for a second press within 4 seconds. Navigation is
    // driven by AccountLibraryView like the offline cache list.
    public sealed class ScreenshotGalleryView : UserControl
    {
        private const double TileWidth = 232, ThumbWidth = 208, ThumbHeight = 117;

        private sealed class Tile
        {
            public ScreenshotStore.Entry Entry;
            public Button Button;
        }

        private readonly List<Tile> _tiles = new List<Tile>();
        private readonly VariableSizedWrapGrid _wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = TileWidth };
        private readonly ScrollViewer _scroll;
        private readonly TextBlock _summary, _empty, _hint;
        private readonly Button _deleteAll;
        private DateTimeOffset _deleteAllArmed = DateTimeOffset.MinValue;
        private int _index;
        private int _loadVersion;

        // Full-screen viewer.
        private readonly Grid _viewer;
        private readonly Image _viewerImage = new Image { Stretch = Stretch.Uniform };
        private readonly TextBlock _viewerCaption, _viewerHint;
        private readonly Button _viewerPrevious, _viewerDelete, _viewerSend, _viewerNext, _viewerClose;
        private bool _sending;
        private DateTimeOffset _deleteArmed = DateTimeOffset.MinValue;
        private int _viewerIndex = -1;

        public ScreenshotGalleryView()
        {
            RequiresPointer = RequiresPointer.Never;
            var root = new Grid { RowSpacing = 10 };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _summary = Text("已保存的截图", 22, true); _summary.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(_summary);
            _deleteAll = MakeButton("全部删除", DeleteAll);
            Grid.SetColumn(_deleteAll, 1); header.Children.Add(_deleteAll);
            root.Children.Add(header);

            _scroll = new ScrollViewer { Content = _wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, IsTabStop = false, Padding = new Thickness(0, 4, 0, 4) };
            Grid.SetRow(_scroll, 1); root.Children.Add(_scroll);
            _empty = Text("还没有截图。按手柄的 View 键（电脑上按 F12）截图，截图会保存在这里。", 20);
            _empty.Foreground = Secondary(); _empty.TextWrapping = TextWrapping.Wrap; _empty.TextAlignment = TextAlignment.Center;
            _empty.HorizontalAlignment = HorizontalAlignment.Center; _empty.VerticalAlignment = VerticalAlignment.Center; _empty.MaxWidth = 760;
            Grid.SetRow(_empty, 1); root.Children.Add(_empty);
            _hint = Text("A 查看大图 · Y 全部删除 · 最多保留最近 " + ScreenshotStore.MaximumKept + " 张" + (RelayLink.Supported ? " · 大图里可传到手机或电脑（需配对 DanmuDeck Relay）" : " · 截图保存在本机"), 15); _hint.Foreground = Secondary();
            Grid.SetRow(_hint, 2); root.Children.Add(_hint);

            // Full-screen picture viewer: dark in either interface theme.
            _viewer = new Grid { Background = new SolidColorBrush(Color.FromArgb(250, 0, 0, 0)), RequestedTheme = ElementTheme.Dark, Visibility = Visibility.Collapsed, Padding = new Thickness(24, 12, 24, 12), RowSpacing = 10 };
            _viewer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _viewer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _viewer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _viewer.Children.Add(_viewerImage);
            _viewerCaption = Text("", 17, true); _viewerCaption.Foreground = AppTheme.Fixed(255, 242, 242, 247); _viewerCaption.HorizontalAlignment = HorizontalAlignment.Center; _viewerCaption.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetRow(_viewerCaption, 1); _viewer.Children.Add(_viewerCaption);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
            _viewerPrevious = MakeButton("‹ 上一张", () => Step(-1));
            _viewerDelete = MakeButton("删除", DeleteCurrent);
            _viewerSend = MakeButton(SendLabel, SendCurrent);
            if (!RelayLink.Supported) _viewerSend.Visibility = Visibility.Collapsed;
            _viewerNext = MakeButton("下一张 ›", () => Step(1));
            _viewerClose = MakeButton("返回", () => CloseViewer());
            foreach (var button in new[] { _viewerPrevious, _viewerDelete, _viewerSend, _viewerNext, _viewerClose }) buttons.Children.Add(button);
            _viewerHint = Text("←/→ 选择 · A 确认 · Y 删除 · B 返回", 14); _viewerHint.Foreground = AppTheme.Fixed(255, 142, 142, 147); _viewerHint.VerticalAlignment = VerticalAlignment.Center;
            buttons.Children.Add(_viewerHint);
            Grid.SetRow(buttons, 2); _viewer.Children.Add(buttons);
            Grid.SetRowSpan(_viewer, 3); root.Children.Add(_viewer);
            Content = root;
        }

        public bool ViewerOpen => _viewer.Visibility == Visibility.Visible;
        public bool HasRows => _tiles.Count > 0;

        public void Show() => _ = ReloadAsync(false);
        public void Hide() { CloseViewer(false); _viewerImage.Source = null; }

        private async Task ReloadAsync(bool focus)
        {
            int version = ++_loadVersion;
            IReadOnlyList<ScreenshotStore.Entry> entries;
            try { entries = await ScreenshotStore.ListAsync(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { entries = Array.Empty<ScreenshotStore.Entry>(); _summary.Text = "截图读取失败：" + ex.Message; }
            if (version != _loadVersion) return;
            _tiles.Clear(); _wrap.Children.Clear();
            foreach (var entry in entries)
            {
                var tile = new Tile { Entry = entry, Button = BuildTile(entry) };
                _tiles.Add(tile); _wrap.Children.Add(tile.Button);
            }
            _index = Math.Max(0, Math.Min(_index, _tiles.Count - 1));
            _empty.Visibility = _tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _deleteAll.Visibility = _tiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _summary.Text = "已保存的截图" + (_tiles.Count > 0 ? " · " + _tiles.Count + " 张" : "");
            ResetDeleteAll();
            if (focus) FocusCurrent();
        }

        private Button BuildTile(ScreenshotStore.Entry entry)
        {
            var image = new Image { Width = ThumbWidth, Height = ThumbHeight, Stretch = Stretch.UniformToFill };
            var panel = new StackPanel { Spacing = 6, Width = ThumbWidth };
            panel.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = Brush(255, 44, 44, 46), Width = ThumbWidth, Height = ThumbHeight, Child = image });
            var title = Text(entry.Title.Length > 0 ? entry.Title : "页面截图", 15, true);
            title.TextTrimming = TextTrimming.CharacterEllipsis; title.MaxLines = 1;
            panel.Children.Add(title);
            var time = Text(entry.Taken.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), 13); time.Foreground = Secondary();
            panel.Children.Add(time);
            var button = new Button
            {
                Content = panel, Padding = new Thickness(8), Margin = new Thickness(0, 0, 12, 14), Background = Brush(255, 28, 28, 30),
                BorderThickness = new Thickness(3), BorderBrush = new SolidColorBrush(Colors.Transparent), CornerRadius = new CornerRadius(14),
                HorizontalContentAlignment = HorizontalAlignment.Left, UseSystemFocusVisuals = false, RequiresPointer = RequiresPointer.Never
            };
            button.GotFocus += (s, e) => { button.BorderBrush = AppTheme.Brush(Colors.White); int i = _tiles.FindIndex(t => t.Button == button); if (i >= 0) _index = i; };
            button.LostFocus += (s, e) => button.BorderBrush = new SolidColorBrush(Colors.Transparent);
            button.Click += (s, e) => { int i = _tiles.FindIndex(t => t.Button == button); if (i >= 0) OpenViewer(i); };
            _ = LoadThumbAsync(entry, image);
            return button;
        }

        private static async Task LoadThumbAsync(ScreenshotStore.Entry entry, Image image)
        {
            try
            {
                using (var stream = await entry.File.OpenReadAsync())
                {
                    var bitmap = new BitmapImage { DecodePixelWidth = (int)ThumbWidth * 2 };
                    await bitmap.SetSourceAsync(stream);
                    image.Source = bitmap;
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { /* The tile keeps its placeholder. */ }
        }

        // ---- Focus and navigation, driven by AccountLibraryView ----------

        private int Columns => Math.Max(1, (int)Math.Floor(Math.Max(TileWidth, _scroll.ActualWidth) / TileWidth));

        public void FocusCurrent()
        {
            if (ViewerOpen) { _viewerClose.Focus(FocusState.Keyboard); return; }
            if (_tiles.Count == 0) { if (_deleteAll.Visibility == Visibility.Visible) _deleteAll.Focus(FocusState.Keyboard); return; }
            _index = Math.Max(0, Math.Min(_index, _tiles.Count - 1));
            _tiles[_index].Button.Focus(FocusState.Keyboard);
            _tiles[_index].Button.StartBringIntoView();
        }

        // false: leave the view upwards (to the page header).
        internal bool Navigate(PlayerDirection direction)
        {
            if (ViewerOpen)
            {
                // ←/→ move along the button row; ↑/↓ stay in the viewer.
                if (direction == PlayerDirection.Left) MoveViewerButton(-1);
                else if (direction == PlayerDirection.Right) MoveViewerButton(1);
                return true;
            }
            var focused = FocusManager.GetFocusedElement();
            if (ReferenceEquals(focused, _deleteAll))
            {
                if (direction == PlayerDirection.Down && _tiles.Count > 0) { FocusCurrent(); return true; }
                return direction != PlayerDirection.Up;
            }
            if (_tiles.Count == 0) return false;
            int columns = Columns, target = _index;
            if (direction == PlayerDirection.Left) target = Math.Max(_index / columns * columns, _index - 1);
            else if (direction == PlayerDirection.Right) target = Math.Min(_tiles.Count - 1, _index + 1);
            else if (direction == PlayerDirection.Down) target = Math.Min(_tiles.Count - 1, _index + columns);
            else
            {
                if (_index < columns) { if (_deleteAll.Visibility == Visibility.Visible) { _deleteAll.Focus(FocusState.Keyboard); return true; } return false; }
                target = _index - columns;
            }
            _index = target;
            FocusCurrent();
            return true;
        }

        private void MoveViewerButton(int step)
        {
            var row = new[] { _viewerPrevious, _viewerDelete, _viewerSend, _viewerNext, _viewerClose };
            int index = Array.IndexOf(row, FocusManager.GetFocusedElement() as Button);
            if (index < 0) index = row.Length - 1;
            // Skip 上一张 / 下一张 when they are disabled at either end.
            for (int next = index + step; next >= 0 && next < row.Length; next += step)
                if (row[next].IsEnabled && row[next].Visibility == Visibility.Visible) { row[next].Focus(FocusState.Keyboard); return; }
        }

        public bool Confirm()
        {
            var focused = FocusManager.GetFocusedElement() as Button;
            if (ViewerOpen)
            {
                if (focused == _viewerPrevious) Step(-1);
                else if (focused == _viewerNext) Step(1);
                else if (focused == _viewerDelete) DeleteCurrent();
                else if (focused == _viewerSend) SendCurrent();
                else CloseViewer();
                return true;
            }
            if (focused == _deleteAll) { DeleteAll(); return true; }
            int index = _tiles.FindIndex(tile => tile.Button == focused);
            if (index < 0) return false;
            OpenViewer(index);
            return true;
        }

        // Y / Delete: this picture in the viewer, otherwise 全部删除 (both
        // need a second press).
        public bool DeleteShortcut()
        {
            if (ViewerOpen) { DeleteCurrent(); if (_deleteArmed != DateTimeOffset.MinValue) _viewerDelete.Focus(FocusState.Keyboard); return true; }
            if (_tiles.Count == 0) return false;
            DeleteAll();
            if (_deleteAllArmed != DateTimeOffset.MinValue) _deleteAll.Focus(FocusState.Keyboard);
            return true;
        }

        // B / Esc: the viewer closes first.
        public bool Back()
        {
            if (!ViewerOpen) return false;
            CloseViewer();
            return true;
        }

        // ---- Viewer ------------------------------------------------------

        private async void OpenViewer(int index)
        {
            if (index < 0 || index >= _tiles.Count) return;
            _viewerIndex = index; _index = index;
            _viewer.Visibility = Visibility.Visible;
            ResetDelete();
            if (!_sending) _viewerSend.Content = SendLabel;
            _viewerClose.Focus(FocusState.Keyboard);
            await ShowViewerImageAsync();
        }

        private async Task ShowViewerImageAsync()
        {
            if (_viewerIndex < 0 || _viewerIndex >= _tiles.Count) return;
            var entry = _tiles[_viewerIndex].Entry; int shown = _viewerIndex;
            _viewerCaption.Text = (_viewerIndex + 1) + " / " + _tiles.Count + "  ·  " + (entry.Title.Length > 0 ? entry.Title + "  ·  " : "")
                + entry.Taken.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            _viewerPrevious.IsEnabled = _viewerIndex > 0; _viewerNext.IsEnabled = _viewerIndex + 1 < _tiles.Count;
            try
            {
                using (var stream = await entry.File.OpenReadAsync())
                {
                    var bitmap = new BitmapImage { DecodePixelWidth = 1920 };
                    await bitmap.SetSourceAsync(stream);
                    if (shown == _viewerIndex && ViewerOpen) _viewerImage.Source = bitmap;
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { _viewerCaption.Text = "这张截图读取失败：" + ex.Message; }
        }

        private void Step(int delta)
        {
            if (!ViewerOpen) return;
            int target = _viewerIndex + delta;
            if (target < 0 || target >= _tiles.Count) return;
            _viewerIndex = _index = target;
            ResetDelete();
            if (FocusManager.GetFocusedElement() is Button button && !button.IsEnabled) _viewerClose.Focus(FocusState.Keyboard);
            _ = ShowViewerImageAsync();
        }

        private void CloseViewer(bool focus = true)
        {
            if (!ViewerOpen) return;
            _viewer.Visibility = Visibility.Collapsed;
            _viewerImage.Source = null;
            if (focus) FocusCurrent();
        }

        private async void DeleteCurrent()
        {
            if (_viewerIndex < 0 || _viewerIndex >= _tiles.Count) return;
            if ((DateTimeOffset.UtcNow - _deleteArmed).TotalSeconds >= 4)
            {
                _deleteArmed = DateTimeOffset.UtcNow;
                _viewerDelete.Content = "再按一次删除";
                return;
            }
            var entry = _tiles[_viewerIndex].Entry;
            ResetDelete();
            try { await ScreenshotStore.DeleteAsync(entry.File); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { _viewerCaption.Text = "删除失败：" + ex.Message; return; }
            int at = _viewerIndex;
            _tiles.RemoveAt(at); _wrap.Children.RemoveAt(at);
            _summary.Text = "已保存的截图" + (_tiles.Count > 0 ? " · " + _tiles.Count + " 张" : "");
            _empty.Visibility = _tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _deleteAll.Visibility = _tiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (_tiles.Count == 0) { _index = 0; CloseViewer(false); Focus(FocusState.Programmatic); return; }
            _viewerIndex = _index = Math.Min(at, _tiles.Count - 1);
            _viewerClose.Focus(FocusState.Keyboard);
            await ShowViewerImageAsync();
        }

        // 传到手机 / 传到电脑, after what the paired relay runs on.
        private static string SendLabel => RelayLink.IsPaired ? "传到" + RelayLink.RelayDeviceWord : "传到手机";

        // 传到手机: through the paired DanmuDeck Relay (works on retail Xbox).
        private async void SendCurrent()
        {
            if (_sending || _viewerIndex < 0 || _viewerIndex >= _tiles.Count) return;
            var entry = _tiles[_viewerIndex].Entry;
            var link = RelayLink.Current;
            if (link == null || !link.Online)
            {
                _viewerCaption.Text = link == null || !RelayLink.IsPaired ? RelayLink.NotPairedMessage : RelayLink.OfflineMessage;
                return;
            }
            _sending = true;
            _viewerSend.Content = "正在传输…";
            string failure;
            try { failure = await link.SendFileAsync(entry.File, entry.Title); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { failure = "传输失败：" + ex.Message; }
            _sending = false;
            _viewerSend.Content = SendLabel;
            if (!ViewerOpen) return;
            _viewerCaption.Text = failure ?? "已传到" + RelayLink.RelayDeviceWord + "「" + RelayLink.PairedRelayName + "」，在 DanmuDeck Relay 的「截图」里查看";
        }

        private void ResetDelete() { _deleteArmed = DateTimeOffset.MinValue; _viewerDelete.Content = "删除"; }

        private async void DeleteAll()
        {
            if (_tiles.Count == 0) return;
            if ((DateTimeOffset.UtcNow - _deleteAllArmed).TotalSeconds >= 4)
            {
                _deleteAllArmed = DateTimeOffset.UtcNow;
                _deleteAll.Content = "再按一次删除全部 " + _tiles.Count + " 张";
                return;
            }
            ResetDeleteAll();
            try { await ScreenshotStore.DeleteAllAsync(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { _summary.Text = "删除失败：" + ex.Message; }
            _index = 0;
            await ReloadAsync(false);
            Focus(FocusState.Programmatic);
        }

        private void ResetDeleteAll() { _deleteAllArmed = DateTimeOffset.MinValue; _deleteAll.Content = "全部删除"; }

        private static Button MakeButton(string text, Action action)
        {
            var button = new Button { Content = text, Style = (Style)Application.Current.Resources["TvButtonStyle"], RequiresPointer = RequiresPointer.Never, MinWidth = 96 };
            button.Click += (s, e) => action();
            return button;
        }

        private static TextBlock Text(string text, double size, bool bold = false)
            => new TextBlock { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Brush(255, 242, 242, 247) };
        private static SolidColorBrush Brush(byte a, byte r, byte g, byte b) => AppTheme.Brush(a, r, g, b);
        private static SolidColorBrush Secondary() => Brush(255, 142, 142, 147);
    }
}
