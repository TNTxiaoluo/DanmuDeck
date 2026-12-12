using System;
using System.Globalization;
using BiliXbox.Controls;
using BiliXbox.Services;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    // Test builds only: a danmaku performance readout and a switch between the
    // compositor and the former XAML text paths, for an A/B comparison.
    // F9 shows or hides the readout, F8 switches the renderer. Every five
    // seconds of playback with danmaku a summary goes to the diagnostics log.
    public sealed partial class MainPage
    {
        private DispatcherTimer _danmakuPerfTimer;
        private TextBlock _danmakuPerfText;
        private int _danmakuPerfFrames, _danmakuPerfLogSeconds;
        private DanmakuPerfSample _danmakuPerfTotal;
        private bool _danmakuPerfShown;

        private void InitializeDanmakuPerf()
        {
            if (!AppVersionInfo.IsTestBuild) return;
            _danmakuPerfTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _danmakuPerfTimer.Tick += DanmakuPerfTimer_Tick;
            _danmakuPerfTimer.Start();
        }

        private bool HandleDanmakuPerfKey(VirtualKey key, bool repeat)
        {
            if (!AppVersionInfo.IsTestBuild || (key != VirtualKey.F9 && key != VirtualKey.F8)) return false;
            if (repeat) return true;
            if (key == VirtualKey.F8)
            {
                DanmakuOverlay.SpritesEnabled = !DanmakuOverlay.SpritesEnabled;
                Danmaku.RefreshRenderer();
                SetStatus("弹幕渲染（测试）：" + Danmaku.RenderMode);
                PlaybackDiagnosticsLog.Record("danmaku-renderer mode=" + (DanmakuOverlay.SpritesEnabled ? "composition" : "xaml"));
                return true;
            }
            _danmakuPerfShown = !_danmakuPerfShown;
            if (_danmakuPerfShown)
            {
                if (_danmakuPerfText == null)
                {
                    _danmakuPerfText = new TextBlock
                    {
                        IsHitTestVisible = false, FontSize = 16, Foreground = new SolidColorBrush(Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 24, 24, 0), Padding = new Thickness(10, 6, 10, 6),
                        TextAlignment = TextAlignment.Right
                    };
                    var frame = new Border { Child = _danmakuPerfText, IsHitTestVisible = false,
                        Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)),
                        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 24, 24, 0) };
                    _danmakuPerfText.Margin = new Thickness(0);
                    WatchView.Children.Add(frame);
                }
                ((FrameworkElement)_danmakuPerfText.Parent).Visibility = Visibility.Visible;
                _danmakuPerfText.Text = "弹幕性能（测试）：正在统计…";
                _danmakuPerfFrames = 0;
                CompositionTarget.Rendering += DanmakuPerf_Rendering;
            }
            else
            {
                CompositionTarget.Rendering -= DanmakuPerf_Rendering;
                if (_danmakuPerfText != null) ((FrameworkElement)_danmakuPerfText.Parent).Visibility = Visibility.Collapsed;
            }
            return true;
        }

        private void DanmakuPerf_Rendering(object sender, object args) => ++_danmakuPerfFrames;

        private void DanmakuPerfTimer_Tick(object sender, object args)
        {
            if (_disposed) { _danmakuPerfTimer?.Stop(); return; }
            var sample = Danmaku.TakePerfSample();
            int frames = _danmakuPerfFrames; _danmakuPerfFrames = 0;
            if (_danmakuPerfShown && _danmakuPerfText != null)
            {
                double average = sample.Ticks > 0 ? sample.WorkMilliseconds / sample.Ticks : 0;
                _danmakuPerfText.Text = "渲染：" + Danmaku.RenderMode + "（F8 切换）\n界面帧率：" + frames + " 帧/秒"
                    + "\n弹幕处理：平均 " + average.ToString("0.00", CultureInfo.InvariantCulture) + " ms，最长 "
                    + sample.MaxWorkMilliseconds.ToString("0.00", CultureInfo.InvariantCulture) + " ms，" + sample.Ticks + " 次/秒"
                    + "\n同屏 " + sample.Visible + " 条，新出现 " + sample.Admitted + " 条/秒";
            }
            if (!_watching || sample.Ticks == 0)
            {
                _danmakuPerfTotal = new DanmakuPerfSample(); _danmakuPerfLogSeconds = 0;
                return;
            }
            _danmakuPerfTotal.Ticks += sample.Ticks; _danmakuPerfTotal.Admitted += sample.Admitted;
            _danmakuPerfTotal.WorkMilliseconds += sample.WorkMilliseconds;
            _danmakuPerfTotal.Visible = Math.Max(_danmakuPerfTotal.Visible, sample.Visible);
            _danmakuPerfTotal.MaxWorkMilliseconds = Math.Max(_danmakuPerfTotal.MaxWorkMilliseconds, sample.MaxWorkMilliseconds);
            if (++_danmakuPerfLogSeconds < 5) return;
            var total = _danmakuPerfTotal;
            PlaybackDiagnosticsLog.Record("danmaku-perf mode=" + (DanmakuOverlay.SpritesEnabled ? "composition" : "xaml")
                + " seconds=" + _danmakuPerfLogSeconds + " ticks=" + total.Ticks
                + " avgMs=" + (total.WorkMilliseconds / Math.Max(1, total.Ticks)).ToString("0.000", CultureInfo.InvariantCulture)
                + " maxMs=" + total.MaxWorkMilliseconds.ToString("0.000", CultureInfo.InvariantCulture)
                + " admitted=" + total.Admitted + " peakVisible=" + total.Visible
                + (_danmakuPerfShown ? " uiFps=" + frames : ""));
            _danmakuPerfTotal = new DanmakuPerfSample(); _danmakuPerfLogSeconds = 0;
        }
    }
}
