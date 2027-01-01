using System;
using System.Collections.Generic;
using System.Linq;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        // 画面旋转, 画面比例 and 镜像翻转 belong to the video being watched: its
        // parts and quality changes keep them, another video starts normal.
        private int _videoRotation;
        private VideoAspectMode _videoAspect;
        private bool _videoMirrored;
        private string _videoPictureOwner;
        private OptionRow _rotationRow, _aspectRow;
        private Button _mirrorOption;
        private readonly List<OptionRow> _optionRows = new List<OptionRow>();

        private void InitializeVideoPicture()
        {
            _rotationRow = AddOptionRow(Enumerable.Range(0, VideoRotation.Count).Select(turns =>
                new KeyValuePair<string, object>(turns == 0 ? "画面旋转：正常" : "画面顺时针旋转 " + VideoRotation.Labels[turns], new VideoRotationIcon(turns))),
                turns => ChangeVideoPicture(() => _videoRotation = turns));
            _aspectRow = AddOptionRow(VideoRotation.AspectLabels.Select(label => new KeyValuePair<string, object>("画面比例：" + label, label)),
                index => ChangeVideoPicture(() => _videoAspect = (VideoAspectMode)index));
            _mirrorOption = AddExperienceButton("镜像翻转", () => ChangeVideoPicture(() => _videoMirrored = !_videoMirrored));
            UpdateVideoPictureUi();
            Player.SizeChanged += (s, e) => UpdatePlayerTransform();
        }

        // Each choice is its accessible name and what the button shows.
        private OptionRow AddOptionRow(IEnumerable<KeyValuePair<string, object>> choices, Action<int> select)
        {
            var row = new OptionRow { Title = new TextBlock { FontSize = 16 } };
            ExperienceOptions.Children.Add(row.Title);
            var grid = new Grid { ColumnSpacing = 8 };
            foreach (var choice in choices)
            {
                int index = row.Buttons.Count;
                Action action = () => select(index);
                var button = new Button
                {
                    Style = (Style)Application.Current.Resources["TvRowButtonStyle"], Tag = action, Content = choice.Value, FontSize = 16,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                    Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(3)
                };
                AutomationProperties.SetName(button, choice.Key);
                ToolTipService.SetToolTip(button, choice.Key);
                button.Click += (s, e) => { if (!IgnorePlayerClick()) action(); };
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(button, index);
                grid.Children.Add(button);
                row.Buttons.Add(button);
                _experienceOptions.Add(button);
            }
            ExperienceOptions.Children.Add(grid);
            _optionRows.Add(row);
            return row;
        }

        private void ShowOptionRow(OptionRow row, string title, int selected)
        {
            row.Title.Text = title;
            row.Selected = selected;
            var chosen = new SolidColorBrush(AppTheme.AccentColor);
            for (int index = 0; index < row.Buttons.Count; ++index)
                row.Buttons[index].BorderBrush = index == selected ? chosen : new SolidColorBrush(Windows.UI.Colors.Transparent);
        }

        private bool MoveOptionRowFocus(Control current, PlayerDirection direction)
        {
            var target = _optionRows.Select(row => row.Move(current, direction)).FirstOrDefault(button => button != null);
            if (target == null) return false;
            FocusGamepadControl(target);
            return true;
        }

        private bool IsOptionRowStop(Control option, Control current)
        {
            var row = option is Button button ? _optionRows.FirstOrDefault(item => item.Buttons.Contains(button)) : null;
            return row == null || row.IsStop((Button)option, current);
        }

        private string CurrentVideoPictureOwner => _playingEpisodeItem != null ? "ss" + _playingEpisodeItem.SeasonId : _video?.Bvid;

        private void ChangeVideoPicture(Action change)
        {
            change();
            _videoPictureOwner = CurrentVideoPictureOwner;
            ApplyVideoPicture();
        }

        // Called for every new source, before it is shown.
        private void PrepareVideoPicture()
        {
            string owner = CurrentVideoPictureOwner;
            if (_videoPictureOwner != owner)
            {
                _videoRotation = 0; _videoAspect = VideoAspectMode.Fit; _videoMirrored = false;
                _videoPictureOwner = owner;
            }
            ApplyVideoPicture();
        }

        private void ApplyVideoPicture()
        {
            if (_disposed) return;
            ApplyVideoAspect();
            UpdateVideoPictureUi();
            PlaybackDiagnosticsLog.Record("video-picture degrees=" + 90 * _videoRotation + " mirrored=" + _videoMirrored + " aspect=" + _videoAspect);
        }

        // The area the picture may use; side-by-side comments take their part.
        private Windows.Foundation.Size VideoArea => new Windows.Foundation.Size(
            Math.Max(0, WatchView.ActualWidth - DanmakuMaskHost.Margin.Right), Math.Max(0, WatchView.ActualHeight));

        // The player view itself is turned and mirrored, so danmaku, subtitles
        // and controls are not affected. PlaybackSession.PlaybackRotation is not
        // used: it letterboxes the turned picture inside the upright frame,
        // which no Stretch mode can undo. A quarter turn needs a view as wide
        // as the area is high; the margins make that room in the layout.
        private void ApplyVideoAspect()
        {
            var area = VideoArea;
            double side = DanmakuMaskHost.Margin.Right, width = area.Width, height = area.Height;
            if (width <= 0 || height <= 0) { Player.Margin = new Thickness(0, 0, side, 0); return; }
            if (VideoRotation.ForcesRatio(_videoAspect))
                VideoRotation.Layout(area.Width, area.Height, 1, 0, _videoAspect, out _, out _, out width, out height);
            if (VideoRotation.SwapsSides(_videoRotation)) { double swap = width; width = height; height = swap; }
            double x = (area.Width - width) / 2, y = (area.Height - height) / 2;
            Player.Margin = new Thickness(x, y, x + side, y);
            Player.Stretch = _videoAspect == VideoAspectMode.Fit ? Stretch.Uniform : _videoAspect == VideoAspectMode.Fill ? Stretch.UniformToFill : Stretch.Fill;
            UpdatePlayerTransform();
        }

        private void UpdatePlayerTransform()
        {
            double width = Player.ActualWidth, height = Player.ActualHeight;
            var padding = FfmpegPaddingTransform(width, height);
            if (_videoRotation == 0 && !_videoMirrored) { Player.RenderTransform = padding; return; }
            var group = new TransformGroup();
            if (padding != null) group.Children.Add(padding);
            // Mirrors first, then turns.
            group.Children.Add(new CompositeTransform
            {
                CenterX = width / 2, CenterY = height / 2, ScaleX = _videoMirrored ? -1 : 1, Rotation = 90 * _videoRotation
            });
            Player.RenderTransform = group;
        }
        private void UpdateVideoPictureUi()
        {
            if (_mirrorOption == null) return;
            ShowOptionRow(_rotationRow, "画面旋转：" + VideoRotation.Labels[_videoRotation], _videoRotation);
            ShowOptionRow(_aspectRow, "画面比例：" + VideoRotation.AspectLabels[(int)_videoAspect], (int)_videoAspect);
            _mirrorOption.Content = "镜像翻转：" + (_videoMirrored ? "开" : "关");
        }
    }
}
