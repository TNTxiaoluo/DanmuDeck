using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace BiliXbox.Controls
{
    // Full-screen black page with a clock and, optionally, a cover from the
    // loaded feed. The group fades out and returns somewhere else every few
    // seconds, so no pixel stays lit. MainPage decides when it shows.
    public sealed class ScreenSaverView : UserControl
    {
        private const double DesignWidth = 1280, DesignHeight = 720, SafeMargin = 44, CardWidth = 480;
        private const int MoveSeconds = 20;
        private readonly Canvas _canvas = new Canvas { Width = DesignWidth, Height = DesignHeight };
        private readonly StackPanel _group = new StackPanel { Width = CardWidth, Spacing = 4 };
        private readonly TextBlock _time, _date, _title, _owner;
        private readonly Border _cover = new Border { Width = CardWidth, Height = CardWidth * 9 / 16, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 16, 0, 8) };
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly Random _random = new Random();
        private List<VideoItem> _videos = new List<VideoItem>();
        private int _index, _seconds;
        private Storyboard _fade;

        public ScreenSaverView()
        {
            IsTabStop = true;
            UseSystemFocusVisuals = false;
            RequiresPointer = RequiresPointer.Never;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Stretch;
            AutomationProperties.SetName(this, "屏保，按任意键返回");
            _time = Text(72, 235, FontWeights.SemiLight);
            _date = Text(20, 170, FontWeights.Normal);
            _title = Text(20, 215, FontWeights.SemiBold);
            _title.TextWrapping = TextWrapping.Wrap; _title.MaxLines = 2;
            _owner = Text(15, 140, FontWeights.Normal);
            foreach (var child in new UIElement[] { _time, _date, _cover, _title, _owner }) _group.Children.Add(child);
            _canvas.Children.Add(_group);
            var root = new Grid { Background = AppTheme.Fixed(255, 0, 0, 0) };
            root.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = _canvas });
            Content = root;
            _timer.Tick += Tick;
            Unloaded += (sender, args) => Stop();
        }

        internal void Start(IEnumerable<VideoItem> videos, ScreenSaverStyle style)
        {
            Stop();
            _videos = style == ScreenSaverStyle.Clock ? new List<VideoItem>()
                : videos.Where(item => !string.IsNullOrWhiteSpace(item.CoverUrl)).OrderBy(item => _random.Next()).Take(40).ToList();
            _index = 0; _seconds = 0;
            _time.FontSize = _videos.Count > 0 ? 72 : 120;
            _date.FontSize = _videos.Count > 0 ? 20 : 26;
            UpdateClock();
            Visibility = Visibility.Visible;
            Place();
            Fade(1, null);
            _timer.Start();
        }

        internal void Stop()
        {
            _timer.Stop();
            _fade?.Stop(); _fade = null;
            _group.Opacity = 0;
            // Release the decoded cover while the application is in use.
            _cover.Background = null;
            _videos = new List<VideoItem>();
            Visibility = Visibility.Collapsed;
        }

        private void Tick(object sender, object args)
        {
            UpdateClock();
            if (++_seconds < MoveSeconds) return;
            _seconds = 0;
            Fade(0, () => { Place(); Fade(1, null); });
        }

        private void UpdateClock()
        {
            var now = DateTime.Now;
            _time.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            _date.Text = now.Month + "月" + now.Day + "日 星期" + "日一二三四五六"[(int)now.DayOfWeek];
        }

        private void Place()
        {
            var video = _videos.Count > 0 ? _videos[_index++ % _videos.Count] : null;
            ImageBrush brush = null;
            Uri uri;
            if (video != null && Uri.TryCreate(video.CoverUrl, UriKind.Absolute, out uri))
                brush = new ImageBrush { Stretch = Stretch.UniformToFill, Opacity = .85,
                    ImageSource = new BitmapImage { DecodePixelWidth = 720, UriSource = uri } };
            _cover.Background = brush;
            _cover.Visibility = brush == null ? Visibility.Collapsed : Visibility.Visible;
            _title.Text = video?.Title ?? ""; _owner.Text = video?.Owner ?? "";
            _title.Visibility = _title.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _owner.Visibility = _owner.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _group.Measure(new Windows.Foundation.Size(CardWidth, DesignHeight));
            Canvas.SetLeft(_group, Spot(DesignWidth, CardWidth));
            Canvas.SetTop(_group, Spot(DesignHeight, _group.DesiredSize.Height));
        }

        private double Spot(double available, double size)
            => SafeMargin + _random.NextDouble() * Math.Max(0, available - size - 2 * SafeMargin);

        private void Fade(double to, Action completed)
        {
            var animation = new DoubleAnimation { To = to, Duration = TimeSpan.FromSeconds(1.2) };
            Storyboard.SetTarget(animation, _group);
            Storyboard.SetTargetProperty(animation, "Opacity");
            var fade = new Storyboard();
            fade.Children.Add(animation);
            fade.Completed += (sender, args) =>
            {
                if (!ReferenceEquals(fade, _fade)) return;
                _group.Opacity = to;
                completed?.Invoke();
            };
            _fade = fade;
            fade.Begin();
        }

        private static TextBlock Text(double size, byte level, FontWeight weight) => new TextBlock
        { FontSize = size, FontWeight = weight, Foreground = AppTheme.Fixed(255, level, level, level), TextTrimming = TextTrimming.CharacterEllipsis };
    }
}
