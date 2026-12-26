using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.Foundation;
using Windows.Gaming.Input;
using Windows.Media.Playback;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace BiliXbox
{
    // Screen saver: shows after a few idle minutes on any page, also over a
    // paused video, never while a video or live room plays. The input that
    // wakes it is swallowed until released, so it cannot press a button below.
    public sealed partial class MainPage
    {
        private static readonly TimeSpan ScreenSaverSettle = TimeSpan.FromMilliseconds(350);
        private readonly DispatcherTimer _screenSaverTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private bool _screenSaverVisible, _screenSaverDraining, _screenSaverPadNeutral = true;
        private TimeSpan _lastUserActivity, _screenSaverChangedAt;
        private Point? _screenSaverPointer;
        private Control _screenSaverPreviousFocus;

        private bool _screenSaverBlocksInput => _screenSaverVisible || _screenSaverDraining;
        // The press that opened the preview must be released before a press can wake.
        private bool ScreenSaverSettled => _screenSaverPadNeutral && _gamepadClock.Elapsed - _screenSaverChangedAt >= ScreenSaverSettle;

        private void InitializeScreenSaver()
        {
            _screenSaverTimer.Tick += ScreenSaver_Tick;
            _screenSaverTimer.Start();
        }

        private void DisposeScreenSaver()
        {
            _screenSaverTimer.Stop();
            _screenSaverTimer.Tick -= ScreenSaver_Tick;
            ScreenSaver.Stop();
        }

        private bool ScreenSaverMediaActive
        {
            get
            {
                if (_directCastPlayer != null) return true;
                if (_liveVisible && LiveHub.IsPlayingRoom && LiveHub.CastPlayState() == 4) return true;
                if (!_watching || _libraryVisible || _creatorVisible) return false;
                if (_sourceLoading) return true;
                return _wantsPlayback && _media.Source != null && _media.PlaybackSession.PlaybackState != MediaPlaybackState.Paused
                    && _media.PlaybackSession.PlaybackState != MediaPlaybackState.None;
            }
        }

        private void ScreenSaver_Tick(object sender, object args)
        {
            if (_disposed) return;
            bool hidden = _inBackground || !_gamepadWindowActive || !_gamepadWindowVisible;
            bool media;
            try { media = ScreenSaverMediaActive; }
            catch (Exception) { media = true; }
            if (_screenSaverVisible)
            {
                // Playback can start without console input (phone cast, media remote).
                if (hidden || media) HideScreenSaver();
                return;
            }
            if (_screenSaverDraining && ScreenSaverSettled) _screenSaverDraining = false;
            int minutes = ScreenSaverSettings.DelayMinutes;
            if (hidden || media || minutes <= 0 || !_initialized || _dialogOpen || _inputPaneVisible || _relayPairingLayer != null)
            { _lastUserActivity = _gamepadClock.Elapsed; return; }
            if (_gamepadClock.Elapsed - _lastUserActivity >= TimeSpan.FromMinutes(minutes)) ShowScreenSaver(ScreenSaverSettings.Style);
        }

        private void ShowScreenSaver(ScreenSaverStyle style)
        {
            if (_screenSaverVisible || _disposed) return;
            _screenSaverVisible = true;
            _screenSaverDraining = false;
            _screenSaverPadNeutral = _activeGamepad == null;
            _screenSaverChangedAt = _gamepadClock.Elapsed;
            _screenSaverPointer = null;
            _screenSaverPreviousFocus = FocusManager.GetFocusedElement() as Control;
            PlaybackDiagnosticsLog.Record("screen-saver show style=" + style + " watching=" + _watching);
            ScreenSaver.Start(Videos.OfType<VideoItem>().ToList(), style);
            // Outside Root, so routed keys cannot reach the page below.
            ScreenSaver.Focus(FocusState.Programmatic);
            if (_pointerMode) Window.Current.CoreWindow.PointerCursor = null;
        }

        private void HideScreenSaver()
        {
            if (!_screenSaverVisible) return;
            bool restore = ReferenceEquals(FocusManager.GetFocusedElement(), ScreenSaver);
            _screenSaverVisible = false;
            _screenSaverDraining = true;
            _screenSaverChangedAt = _lastUserActivity = _gamepadClock.Elapsed;
            var previous = _screenSaverPreviousFocus; _screenSaverPreviousFocus = null;
            if (restore && (previous == null || !previous.Focus(FocusState.Keyboard)) && !_dialogOpen) RestoreNavigationFocus();
            ScreenSaver.Stop();
            PlaybackDiagnosticsLog.Record("screen-saver hide");
        }

        // Every key and button passes here first; true means it was only a wake-up.
        private bool ScreenSaverConsumesInput()
        {
            _lastUserActivity = _gamepadClock.Elapsed;
            if (_screenSaverVisible)
            {
                if (ScreenSaverSettled) HideScreenSaver();
                return true;
            }
            if (_screenSaverDraining && ScreenSaverSettled) _screenSaverDraining = false;
            return _screenSaverDraining;
        }

        // A resting mouse still sends moves when content changes below it.
        private bool ScreenSaverConsumesPointer(Point position)
        {
            var last = _screenSaverPointer;
            if (last.HasValue && Math.Abs(last.Value.X - position.X) < 4 && Math.Abs(last.Value.Y - position.Y) < 4) return _screenSaverVisible;
            _screenSaverPointer = position;
            if (_screenSaverVisible && !last.HasValue) return true;
            return ScreenSaverConsumesInput() && _screenSaverVisible;
        }

        // Runs every 33 ms with the raw sampler, before navigation reads the pad.
        private void ObserveScreenSaverGamepad()
        {
            bool neutral = true;
            if (_activeGamepad != null)
            {
                var reading = _activeGamepad.GetCurrentReading();
                neutral = reading.Buttons == GamepadButtons.None && reading.LeftTrigger < .2 && reading.RightTrigger < .2
                    && Math.Abs(reading.LeftThumbstickX) < .35 && Math.Abs(reading.LeftThumbstickY) < .35
                    && Math.Abs(reading.RightThumbstickX) < .35 && Math.Abs(reading.RightThumbstickY) < .35;
            }
            // Test the press against the state before it: a new press wakes, a held one does not.
            if (!neutral) ScreenSaverConsumesInput();
            _screenSaverPadNeutral = neutral;
            if (neutral && _screenSaverDraining && ScreenSaverSettled) _screenSaverDraining = false;
        }

        private async Task ShowScreenSaverSettingsAsync()
        {
            int minutes = ScreenSaverSettings.DelayMinutes;
            var style = ScreenSaverSettings.Style;
            var panel = new StackPanel { Spacing = 12 };
            var rows = new List<Button>();
            Button delayRow = null, styleRow = null;
            delayRow = CreateTvPanelRow("", () => { minutes = ScreenSaverSettings.NextDelay(minutes); delayRow.Content = "屏保 · " + ScreenSaverSettings.DelayLabel(minutes); });
            delayRow.Content = "屏保 · " + ScreenSaverSettings.DelayLabel(minutes);
            styleRow = CreateTvPanelRow("", () =>
            {
                style = style == ScreenSaverStyle.Covers ? ScreenSaverStyle.Clock : ScreenSaverStyle.Covers;
                styleRow.Content = "样式 · " + ScreenSaverSettings.StyleLabel(style);
            });
            styleRow.Content = "样式 · " + ScreenSaverSettings.StyleLabel(style);
            var preview = CreateTvPanelRow("立即预览", () => ShowScreenSaver(style));
            panel.Children.Add(delayRow);
            panel.Children.Add(Note("没有操作时启动，视频暂停时也会启动；视频和直播播放中不会启动。按任意键返回，这次按键不会触发其他操作。"));
            panel.Children.Add(styleRow);
            panel.Children.Add(Note("内容每 20 秒换一个位置，避免静止画面烧屏。封面来自首页已加载的视频。"));
            panel.Children.Add(preview);
            rows.Add(delayRow); rows.Add(styleRow); rows.Add(preview);
            if (!await ShowSettingsModuleAsync("屏保", panel, rows)) return;
            ScreenSaverSettings.DelayMinutes = minutes;
            ScreenSaverSettings.Style = style;
            SetStatus("屏保设置已保存。");
        }
    }
}
