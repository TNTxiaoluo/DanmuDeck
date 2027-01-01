using System;
using System.Collections.Generic;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.Media.MediaProperties;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        // 画面旋转 belongs to the video being watched: its parts and quality
        // changes keep it, another video starts upright again.
        private int _videoRotation;
        private string _videoRotationOwner;
        private TextBlock _rotationTitle;
        private readonly List<Button> _rotationOptions = new List<Button>();

        private void InitializeVideoRotation()
        {
            _rotationTitle = new TextBlock { FontSize = 16 };
            ExperienceOptions.Children.Add(_rotationTitle);
            var row = new Grid { ColumnSpacing = 8 };
            for (int index = 0; index < VideoRotation.Count; ++index)
            {
                int turns = index;
                string name = turns == 0 ? "画面旋转：正常" : "画面顺时针旋转 " + VideoRotation.Labels[turns];
                Action action = () => SelectVideoRotation(turns);
                var button = new Button
                {
                    Style = (Style)Application.Current.Resources["TvRowButtonStyle"], Tag = action,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                    Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(3),
                    Content = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE8B9", FontSize = 26,
                        RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                        RenderTransform = new RotateTransform { Angle = 90 * turns }
                    }
                };
                AutomationProperties.SetName(button, name);
                ToolTipService.SetToolTip(button, name);
                button.Click += (s, e) => { if (!IgnorePlayerClick()) action(); };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(button, index);
                row.Children.Add(button);
                _rotationOptions.Add(button);
                _experienceOptions.Add(button);
            }
            ExperienceOptions.Children.Add(row);
            UpdateVideoRotationUi();
        }

        private void SelectVideoRotation(int turns)
        {
            _videoRotation = VideoRotation.Normalize(turns);
            _videoRotationOwner = CurrentVideoRotationOwner;
            ApplyVideoRotation();
        }

        private string CurrentVideoRotationOwner => _playingEpisodeItem != null ? "ss" + _playingEpisodeItem.SeasonId : _video?.Bvid;

        // Called for every new source, before it is shown.
        private void PrepareVideoRotation()
        {
            string owner = CurrentVideoRotationOwner;
            if (_videoRotationOwner != owner) { _videoRotation = 0; _videoRotationOwner = owner; }
            ApplyVideoRotation();
        }

        // The media pipeline turns the frames and fits them into the player, so
        // danmaku, subtitles and controls stay upright.
        private void ApplyVideoRotation()
        {
            if (_disposed) return;
            try
            {
                var rotation = (MediaRotation)_videoRotation;
                if (_media.PlaybackSession.PlaybackRotation != rotation)
                {
                    _media.PlaybackSession.PlaybackRotation = rotation;
                    PlaybackDiagnosticsLog.Record("video-rotation degrees=" + 90 * _videoRotation);
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("video-rotation-failed degrees=" + 90 * _videoRotation + " hresult=" + ex.HResult.ToString("X8"));
                _videoRotation = 0;
                SetStatus("这个视频暂时不能旋转画面");
            }
            UpdateFfmpegPaddingView();
            UpdateVideoRotationUi();
        }

        private void UpdateVideoRotationUi()
        {
            if (_rotationTitle == null) return;
            _rotationTitle.Text = "画面旋转：" + VideoRotation.Labels[_videoRotation];
            var selected = new SolidColorBrush(AppTheme.AccentColor);
            for (int index = 0; index < _rotationOptions.Count; ++index)
                _rotationOptions[index].BorderBrush = index == _videoRotation ? selected : new SolidColorBrush(Windows.UI.Colors.Transparent);
        }

        // The four icons are one row of the vertical settings list.
        private bool MoveVideoRotationFocus(Control current, Controls.PlayerDirection direction)
        {
            int index = current is Button button ? _rotationOptions.IndexOf(button) : -1;
            if (index < 0 || (direction != Controls.PlayerDirection.Left && direction != Controls.PlayerDirection.Right)) return false;
            index += direction == Controls.PlayerDirection.Right ? 1 : -1;
            FocusGamepadControl(_rotationOptions[Math.Max(0, Math.Min(_rotationOptions.Count - 1, index))]);
            return true;
        }

        private bool IsVideoRotationRowStop(Control option, Control current)
        {
            if (!(option is Button button) || !_rotationOptions.Contains(button)) return true;
            return current is Button focused && _rotationOptions.Contains(focused) ? button == focused : button == _rotationOptions[_videoRotation];
        }
    }
}