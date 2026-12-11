using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Services;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace BiliXbox
{
    // Top navigation order / visibility and the interface theme.
    public sealed partial class MainPage
    {
        private List<NavTabEntry> _navTabs = NavTabSettings.Load();

        private Button NavTabButton(NavTab tab)
        {
            switch (tab)
            {
                case NavTab.Live: return LiveSectionButton;
                case NavTab.Recommendations: return HomeButton;
                case NavTab.Popular: return PopularSectionButton;
                case NavTab.Animation: return AnimationSectionButton;
                case NavTab.Film: return FilmSectionButton;
                case NavTab.History: return HomeHistoryButton;
                case NavTab.Favorites: return HomeFavoritesButton;
                default: return HomeActivityButton;
            }
        }

        private Control[] HomeHeaderControls => _navTabs.Select(entry => (Control)NavTabButton(entry.Tab))
            .Concat(new Control[] { HeaderSearchButton, AccountButton }).ToArray();

        private List<HomeSection> VisibleSections => _navTabs.Where(entry => entry.IsSection && entry.Visible)
            .Select(entry => (HomeSection)(int)entry.Tab).ToList();

        private bool IsSectionTabVisible(HomeSection section) => _navTabs.Any(entry => entry.IsSection && entry.Visible && (int)entry.Tab == (int)section);

        // Position of a section in the configured bar, for slide direction.
        private int SectionOrder(HomeSection section) => _navTabs.FindIndex(entry => (int)entry.Tab == (int)section && entry.IsSection);

        private void ApplyNavTabs()
        {
            var focused = FocusManager.GetFocusedElement();
            NavTabsPanel.Children.Clear();
            foreach (var entry in _navTabs)
            {
                var button = NavTabButton(entry.Tab);
                button.Visibility = entry.Visible ? Visibility.Visible : Visibility.Collapsed;
                NavTabsPanel.Children.Add(button);
            }
            _feedNavigation.Home = (HomeSection)(int)NavTabSettings.HomeTab(_navTabs);
            if (focused is Button button2 && NavTabsPanel.Children.Contains(button2) && button2.Visibility == Visibility.Visible)
                button2.Focus(FocusState.Programmatic);
        }

        // LB / RB walk the visible sections in the configured order.
        private HomeSection? AdjacentSection(HomeSection current, int step)
        {
            var sections = VisibleSections;
            if (sections.Count == 0) return null;
            int index = sections.IndexOf(current);
            if (index < 0) return sections[0];
            return sections[Math.Max(0, Math.Min(sections.Count - 1, index + Math.Sign(step)))];
        }

        private async Task ShowAppearanceSettingsAsync()
        {
            if (_disposed || _dialogOpen) return;
            var draftTabs = _navTabs.Select(entry => new NavTabEntry(entry.Tab, entry.Visible)).ToList();
            var draftTheme = AppTheme.Choice;
            AppThemeChoice? previewTheme = null;
            var rows = new List<Button>();
            var themeChoices = new[] { AppThemeChoice.Dark, AppThemeChoice.Light, AppThemeChoice.System };
            var themeButtons = new List<Button>();
            var tabButtons = new List<Button>();
            var previewHost = new Border { Width = 404, HorizontalAlignment = HorizontalAlignment.Left };
            var previewCaption = new TextBlock { FontSize = 14, Opacity = .7, TextWrapping = TextWrapping.Wrap };
            var notice = new TextBlock { FontSize = 14, Opacity = .75, TextWrapping = TextWrapping.Wrap, MinHeight = 20 };

            void RenderPreview()
            {
                var theme = previewTheme ?? draftTheme;
                bool light = AppTheme.Resolve(theme);
                previewHost.Child = BuildInterfacePreview(light, draftTabs);
                previewCaption.Text = "预览：" + AppTheme.Label(theme) + (theme == AppThemeChoice.System ? "（当前系统为" + (light ? "浅色" : "深色") + "）" : "")
                    + (previewTheme != null && previewTheme != draftTheme ? ControlHints.ThemePreviewSelect : "");
            }

            void UpdateThemeButtons()
            {
                for (int index = 0; index < themeButtons.Count; ++index)
                    themeButtons[index].Content = (themeChoices[index] == draftTheme ? "✓ " : "") + AppTheme.Label(themeChoices[index])
                        + (themeChoices[index] == AppThemeChoice.Dark ? "（默认）" : "");
            }

            void UpdateTabRows()
            {
                for (int index = 0; index < tabButtons.Count; ++index)
                {
                    var entry = draftTabs[index];
                    var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, Width = 380 };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.Children.Add(new TextBlock { Text = (index + 1).ToString(), Opacity = .55, FontSize = 16 });
                    var name = new TextBlock { Text = NavTabSettings.Label(entry.Tab) + (entry.IsSection ? "" : "（个人）"), FontSize = 17,
                        Opacity = entry.Visible ? 1 : .45 };
                    Grid.SetColumn(name, 1); grid.Children.Add(name);
                    var state = new TextBlock { Text = entry.Visible ? "显示" : "已隐藏", FontSize = 15, Opacity = entry.Visible ? .8 : .55 };
                    Grid.SetColumn(state, 2); grid.Children.Add(state);
                    tabButtons[index].Content = grid;
                    Windows.UI.Xaml.Automation.AutomationProperties.SetName(tabButtons[index],
                        "第 " + (index + 1) + " 个标签 " + NavTabSettings.Label(entry.Tab) + "，" + (entry.Visible ? "显示" : "已隐藏"));
                }
            }

            void Notice(string text) => notice.Text = text;

            void ToggleTab(int index)
            {
                var entry = draftTabs[index];
                if (entry.Visible && entry.IsSection && draftTabs.Count(item => item.IsSection && item.Visible) == 1)
                { Notice("至少保留一个分区标签（直播 / 推荐 / 热门 / 番剧 / 影视）。"); return; }
                entry.Visible = !entry.Visible;
                Notice(NavTabSettings.Label(entry.Tab) + (entry.Visible ? " 已显示" : " 已隐藏"));
                UpdateTabRows(); RenderPreview();
            }

            bool MoveTab(Button focused, int step)
            {
                int index = tabButtons.IndexOf(focused);
                if (index < 0) return false;
                int target = index + step;
                if (target < 0 || target >= draftTabs.Count) return true;
                var moving = draftTabs[index];
                draftTabs[index] = draftTabs[target]; draftTabs[target] = moving;
                Notice(NavTabSettings.Label(moving.Tab) + " 移到第 " + (target + 1) + " 位");
                UpdateTabRows(); RenderPreview();
                FocusGamepadControl(tabButtons[target]);
                return true;
            }

            foreach (var choice in themeChoices)
            {
                var value = choice;
                Button button = null;
                button = CreateTvPanelRow("", () =>
                {
                    draftTheme = value; previewTheme = value;
                    UpdateThemeButtons(); RenderPreview();
                });
                button.HorizontalAlignment = HorizontalAlignment.Left; button.MinWidth = 120; button.Padding = new Thickness(16, 8, 16, 8);
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.GotFocus += (s, e) => { previewTheme = value; RenderPreview(); };
                themeButtons.Add(button);
            }
            for (int index = 0; index < draftTabs.Count; ++index)
            {
                int position = index;
                var button = CreateTvPanelRow("", () => ToggleTab(position));
                button.MinHeight = 40; button.Padding = new Thickness(16, 7, 16, 7);
                button.GotFocus += (s, e) => { if (previewTheme != null) { previewTheme = null; RenderPreview(); } };
                tabButtons.Add(button);
            }
            var reset = CreateTvPanelRow("恢复默认", () =>
            {
                var defaults = NavTabSettings.Defaults();
                for (int index = 0; index < draftTabs.Count; ++index) draftTabs[index] = defaults[index];
                Notice("已恢复默认顺序，全部标签显示。保存后生效。");
                UpdateTabRows(); RenderPreview();
            });
            var save = CreateTvPanelRow("保存", () => FinishTvPanel(true));
            var cancel = CreateTvPanelRow("取消", () => FinishTvPanel(false));
            var bottom = new[] { reset, save, cancel };
            foreach (var button in bottom)
            {
                button.HorizontalAlignment = HorizontalAlignment.Left; button.MinWidth = 110;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.GotFocus += (s, e) => { if (previewTheme != null) { previewTheme = null; RenderPreview(); } };
            }
            rows.AddRange(themeButtons); rows.AddRange(tabButtons); rows.AddRange(bottom);

            var left = new StackPanel { Spacing = 8, Width = 412 };
            left.Children.Add(new TextBlock { Text = "主题", FontSize = 19, FontWeight = FontWeights.SemiBold });
            var themeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            foreach (var button in themeButtons) themeRow.Children.Add(button);
            left.Children.Add(themeRow);
            left.Children.Add(new TextBlock { Text = ControlHints.AppearanceNavBar, FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
            var tabList = new StackPanel { Spacing = 4 };
            foreach (var button in tabButtons) tabList.Children.Add(button);
            left.Children.Add(tabList);
            var bottomRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
            foreach (var button in bottom) bottomRow.Children.Add(button);
            left.Children.Add(bottomRow);

            var right = new StackPanel { Spacing = 10, Margin = new Thickness(28, 0, 0, 0) };
            right.Children.Add(new TextBlock { Text = "界面预览", FontSize = 19, FontWeight = FontWeights.SemiBold });
            right.Children.Add(previewHost);
            right.Children.Add(previewCaption);
            right.Children.Add(notice);
            right.Children.Add(new TextBlock { Text = "焦点停在主题上时预览会切换成该主题；导航栏预览按当前顺序显示，隐藏的标签不出现。保存后立即生效，"
                + "个别系统弹出菜单在重启应用后跟随新主题。", FontSize = 13, Opacity = .6, TextWrapping = TextWrapping.Wrap });

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.Children.Add(left);
            Grid.SetColumn(right, 1); content.Children.Add(right);

            UpdateThemeButtons(); UpdateTabRows(); RenderPreview();
            Button selectedTheme = themeButtons[Array.IndexOf(themeChoices, draftTheme)];

            _tvPanelGridNavigation = (direction, focused) =>
            {
                int theme = themeButtons.IndexOf(focused), tab = tabButtons.IndexOf(focused), low = Array.IndexOf(bottom, focused);
                Button target = null;
                if (direction == PlayerDirection.Left || direction == PlayerDirection.Right)
                {
                    int step = direction == PlayerDirection.Left ? -1 : 1;
                    if (theme >= 0) target = themeButtons[Math.Max(0, Math.Min(themeButtons.Count - 1, theme + step))];
                    else if (low >= 0) target = bottom[Math.Max(0, Math.Min(bottom.Length - 1, low + step))];
                }
                else if (direction == PlayerDirection.Up)
                {
                    if (theme >= 0) target = TvPanelCloseButton;
                    else if (tab == 0) target = themeButtons[Math.Max(0, Array.IndexOf(themeChoices, draftTheme))];
                    else if (tab > 0) target = tabButtons[tab - 1];
                    else if (low >= 0) target = tabButtons[tabButtons.Count - 1];
                }
                else
                {
                    if (ReferenceEquals(focused, TvPanelCloseButton) || theme < 0 && tab < 0 && low < 0) target = selectedTheme;
                    else if (theme >= 0) target = tabButtons[0];
                    else if (tab >= 0) target = tab + 1 < tabButtons.Count ? tabButtons[tab + 1] : save;
                }
                if (target != null) FocusGamepadControl(target);
                return true;
            };
            _tvPanelKeyHandler = (key, repeat) =>
            {
                if (key != VirtualKey.GamepadLeftShoulder && key != VirtualKey.GamepadRightShoulder) return false;
                return MoveTab(FocusManager.GetFocusedElement() as Button, key == VirtualKey.GamepadLeftShoulder ? -1 : 1);
            };
            double width = TvPanelBox.Width;
            TvPanelBox.Width = 940;
            bool accepted;
            try { accepted = await ShowTvPanelAsync("外观与导航栏", content, rows, selectedTheme); }
            finally
            {
                _tvPanelGridNavigation = null; _tvPanelKeyHandler = null;
                TvPanelBox.Width = width;
            }
            if (!accepted || _disposed) return;
            NavTabSettings.Save(draftTabs);
            _navTabs = NavTabSettings.Load();
            ApplyNavTabs();
            UpdateSectionButtons();
            AppTheme.Choice = draftTheme;
            AppTheme.Apply(this);
            PlaybackDiagnosticsLog.Record("appearance-save theme=" + draftTheme + " light=" + AppTheme.IsLight
                + " tabs=" + string.Join(",", _navTabs.Select(entry => (entry.Visible ? "" : "-") + entry.Tab)));
            SetStatus("外观已保存：" + AppTheme.Label(draftTheme) + "主题，导航栏 " + _navTabs.Count(entry => entry.Visible) + " 个标签");
        }

        // A miniature of the home page: header with the configured tabs and a
        // few video cards, painted with the dark design or its light mapping.
        private static FrameworkElement BuildInterfacePreview(bool light, IList<NavTabEntry> tabs)
        {
            Brush B(byte a, byte r, byte g, byte b)
            {
                var color = Color.FromArgb(a, r, g, b);
                return new SolidColorBrush(light ? AppTheme.ToLight(color) : color);
            }
            var page = new Grid { Padding = new Thickness(12, 10, 12, 8), RowSpacing = 8, Height = 236 };
            page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Grid { ColumnSpacing = 6 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            brand.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Color.FromArgb(255, 251, 114, 153)) });
            brand.Children.Add(new TextBlock { Text = "弹幕舱", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = B(255, 242, 242, 247) });
            header.Children.Add(brand);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
            var selected = tabs.Where(entry => entry.Visible && entry.IsSection).Select(entry => entry.Tab).ToList();
            var current = selected.Contains(NavTab.Recommendations) ? NavTab.Recommendations : selected.FirstOrDefault();
            foreach (var entry in tabs.Where(entry => entry.Visible))
            {
                bool on = entry.Tab == current;
                bar.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 2, 5, 2),
                    Background = on ? B(255, 242, 242, 247) : B(31, 255, 255, 255),
                    Child = new TextBlock { Text = NavTabSettings.Label(entry.Tab), FontSize = 9, Foreground = on ? B(255, 13, 13, 16) : B(242, 255, 255, 255) }
                });
            }
            Grid.SetColumn(bar, 1); header.Children.Add(bar);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            tools.Children.Add(new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 2, 5, 2), Background = B(31, 255, 255, 255),
                Child = new TextBlock { Text = "搜索", FontSize = 9, Foreground = B(242, 255, 255, 255) } });
            tools.Children.Add(new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 2, 5, 2), Background = new SolidColorBrush(Color.FromArgb(255, 251, 114, 153)),
                Child = new TextBlock { Text = "账号", FontSize = 9, Foreground = new SolidColorBrush(Color.FromArgb(255, 13, 13, 16)) } });
            Grid.SetColumn(tools, 2); header.Children.Add(tools);
            page.Children.Add(header);

            var cards = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            Color[] covers = { Color.FromArgb(255, 251, 114, 153), Color.FromArgb(255, 0, 161, 214), Color.FromArgb(255, 255, 179, 71),
                Color.FromArgb(255, 102, 204, 153), Color.FromArgb(255, 153, 119, 238), Color.FromArgb(255, 240, 128, 96),
                Color.FromArgb(255, 72, 187, 210), Color.FromArgb(255, 230, 160, 200) };
            for (int column = 0; column < 4; ++column) cards.ColumnDefinitions.Add(new ColumnDefinition());
            for (int row = 0; row < 2; ++row) cards.RowDefinitions.Add(new RowDefinition());
            for (int index = 0; index < 8; ++index)
            {
                var card = new StackPanel { Spacing = 3 };
                var cover = new Grid { Height = 44, CornerRadius = new CornerRadius(5), Background = B(255, 28, 28, 30) };
                cover.Children.Add(new Rectangle
                {
                    Fill = new LinearGradientBrush
                    {
                        StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1),
                        GradientStops = { new GradientStop { Color = covers[index], Offset = 0 },
                            new GradientStop { Color = Color.FromArgb(90, covers[index].R, covers[index].G, covers[index].B), Offset = 1 } }
                    },
                    Opacity = .85
                });
                if (index == 0) cover.Children.Add(new Border { BorderBrush = B(255, 255, 255, 255), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(5) });
                card.Children.Add(cover);
                card.Children.Add(new Rectangle { Height = 5, RadiusX = 2, RadiusY = 2, Fill = B(255, 242, 242, 247), Width = 64, HorizontalAlignment = HorizontalAlignment.Left });
                card.Children.Add(new Rectangle { Height = 4, RadiusX = 2, RadiusY = 2, Fill = B(255, 142, 142, 147), Width = 38, HorizontalAlignment = HorizontalAlignment.Left });
                Grid.SetColumn(card, index % 4); Grid.SetRow(card, index / 4);
                cards.Children.Add(card);
            }
            Grid.SetRow(cards, 1); page.Children.Add(cards);

            var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            footer.Children.Add(new TextBlock { Text = ControlHints.Confirm, FontSize = 8, Foreground = B(255, 134, 215, 142) });
            footer.Children.Add(new TextBlock { Text = ControlHints.Back, FontSize = 8, Foreground = B(255, 243, 147, 153) });
            footer.Children.Add(new TextBlock { Text = "Y 搜索", FontSize = 8, Foreground = B(255, 234, 209, 132) });
            footer.Children.Add(new TextBlock { Text = ControlHints.AppearanceSections, FontSize = 8, Foreground = B(153, 242, 242, 247) });
            Grid.SetRow(footer, 2); page.Children.Add(footer);

            return new Border
            {
                CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Background = B(255, 13, 13, 16),
                BorderBrush = new SolidColorBrush(light ? Color.FromArgb(60, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255)),
                Child = page
            };
        }
    }
}
