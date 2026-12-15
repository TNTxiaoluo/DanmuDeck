using System;
using System.Linq;
using BiliXbox.Controls;
using BiliXbox.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    // Windows PC (self-built packages): the window fills without black bars,
    // F11 / Alt+Enter / double-click toggle full screen, focus follows the
    // mouse, the wheel changes the volume in the player and holding → plays
    // at 2×. Everything here is skipped on Xbox, whose layout and input stay
    // exactly as before.
    public sealed partial class MainPage
    {
        private static bool IsDesktop => DeviceLabel.IsDesktop;
        private Control _hoverFocus;
        private DateTimeOffset? _rightKeyDownAt;
        private bool _rightKeyBoost;

        private void InitializeDesktop()
        {
            if (!IsDesktop) return;
            try { ApplicationView.GetForCurrentView().SetPreferredMinSize(new Size(500, 400)); } catch (Exception) { }
            Window.Current.CoreWindow.Dispatcher.AcceleratorKeyActivated += Desktop_AcceleratorKeyActivated;
            PlayerSurface.DoubleTapped += (sender, args) => { args.Handled = true; ToggleFullScreen(); };
            WatchView.PointerWheelChanged += Desktop_PlayerWheel;
            FillGridColumns(VideoGrid, 224);
            FillGridColumns(UserGrid, 282);
        }

        // Shift pressed and released on its own opens the 简介 / 选集 / 推荐
        // panel (like the controller's down key) and closes it again. Any other
        // key pressed while Shift is held makes it an ordinary combination.
        private bool _shiftAlone;

        private static bool IsShiftKey(VirtualKey key) => key == VirtualKey.Shift || key == VirtualKey.LeftShift || key == VirtualKey.RightShift;

        private bool HandleDesktopPanelKey(KeyRoutedEventArgs args)
        {
            if (!IsDesktop || !IsKeyboardOrigin(args)) return false;
            if (!IsShiftKey(args.Key)) { _shiftAlone = false; return false; }
            if (!args.KeyStatus.WasKeyDown) _shiftAlone = true;
            return true;
        }

        private bool HandleDesktopPanelKeyUp(KeyRoutedEventArgs args)
        {
            if (!IsDesktop || !IsKeyboardOrigin(args) || !IsShiftKey(args.Key)) return false;
            bool alone = _shiftAlone; _shiftAlone = false;
            if (!alone || IsEditingText() || _dialogOpen || _playerUi.Drawer != PlayerDrawer.None) return true;
            if (_pausedRecommendationsVisible) ClosePausedRecommendations();
            else if (CanOpenPausedRecommendations) _ = OpenPausedRecommendationsAsync();
            return true;
        }

        private void DisposeDesktop()
        {
            if (!IsDesktop) return;
            try { Window.Current.CoreWindow.Dispatcher.AcceleratorKeyActivated -= Desktop_AcceleratorKeyActivated; } catch (Exception) { }
        }

        // Fill the whole window: the 1280 × 720 design is scaled by the
        // limiting side and the other side gets the extra room.
        private static Size DesktopRootSize(double width, double height)
        {
            double scale = Math.Min(width / 1280, height / 720);
            return new Size(Math.Round(width / scale), Math.Round(height / scale));
        }

        // Spread the cards over the whole row: as many columns as fit, each
        // cell widened evenly so the grid lines up with the top bar.
        private static void FillGridColumns(GridView grid, double baseWidth)
        {
            void Apply()
            {
                var wrap = grid.ItemsPanelRoot as ItemsWrapGrid;
                double available = grid.ActualWidth - grid.Padding.Left - grid.Padding.Right;
                if (wrap == null || available <= baseWidth) return;
                int columns = Math.Max(1, (int)Math.Floor(available / baseWidth));
                double width = Math.Floor(available / columns);
                if (Math.Abs(wrap.ItemWidth - width) > .5) wrap.ItemWidth = width;
            }
            grid.SizeChanged += (s, e) => Apply();
            grid.Loaded += (s, e) => Apply();
            grid.LayoutUpdated += (s, e) => { if (grid.ItemsPanelRoot is ItemsWrapGrid wrap && wrap.ItemWidth == baseWidth) Apply(); };
        }

        private static bool IsFullScreen
        {
            get { try { return ApplicationView.GetForCurrentView().IsFullScreenMode; } catch (Exception) { return false; } }
        }

        private void ToggleFullScreen()
        {
            if (!IsDesktop) return;
            var view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode) view.ExitFullScreenMode();
            else if (!view.TryEnterFullScreenMode()) SetStatus("系统未允许进入全屏");
        }

        private void Desktop_AcceleratorKeyActivated(CoreDispatcher sender, AcceleratorKeyEventArgs args)
        {
            if (_disposed || args.KeyStatus.WasKeyDown) return;
            bool systemDown = args.EventType == CoreAcceleratorKeyEventType.SystemKeyDown;
            bool keyDown = args.EventType == CoreAcceleratorKeyEventType.KeyDown;
            if ((systemDown && args.VirtualKey == VirtualKey.Enter) || (keyDown && args.VirtualKey == VirtualKey.F11))
            {
                args.Handled = true;
                ToggleFullScreen();
                return;
            }
            // Esc leaves full screen first, unless a panel or text field is open.
            if (keyDown && args.VirtualKey == VirtualKey.Escape && IsFullScreen && !_dialogOpen && !OwnsTvPanelNavigation
                && !IsEditingText() && !_pausedRecommendationsVisible && _playerUi.Drawer == PlayerDrawer.None)
            {
                args.Handled = true;
                ApplicationView.GetForCurrentView().ExitFullScreenMode();
            }
        }

        // Moving the mouse over a card or button moves focus (and its frame)
        // there, so keyboard / controller navigation continues from it.
        private void FollowPointerFocus(Point position)
        {
            if (!IsDesktop || _watching || _dialogOpen || OwnsTvPanelNavigation || IsEditingText()) return;
            Control target = null;
            try
            {
                foreach (var element in VisualTreeHelper.FindElementsInHostCoordinates(position, Window.Current.Content))
                {
                    if (element is TextBox) return;
                    var control = element as Control;
                    if (control == null || !control.IsEnabled || control.Visibility != Visibility.Visible) continue;
                    if (element is SelectorItem || (element is ButtonBase && control.IsTabStop)) { target = control; break; }
                }
            }
            catch (Exception) { return; }
            if (target == null || ReferenceEquals(target, _hoverFocus) || !FullyVisible(target)) return;
            _hoverFocus = target;
            if (!ReferenceEquals(FocusManager.GetFocusedElement(), target)) target.Focus(FocusState.Keyboard);
        }

        // A card cut off at the edge of its list keeps its place: focusing it
        // would scroll the list under the mouse.
        private static bool FullyVisible(Control target)
        {
            DependencyObject parent = target;
            while (parent != null && !(parent is ScrollViewer)) parent = VisualTreeHelper.GetParent(parent);
            var viewer = parent as ScrollViewer;
            if (viewer == null) return true;
            try
            {
                var bounds = target.TransformToVisual(viewer).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
                return bounds.Top >= -1 && bounds.Bottom <= viewer.ViewportHeight + 1 && bounds.Left >= -1 && bounds.Right <= viewer.ViewportWidth + 1;
            }
            catch (Exception) { return true; }
        }

        private void Desktop_PlayerWheel(object sender, PointerRoutedEventArgs args)
        {
            if (!_watching || _creatorVisible || _libraryVisible || _liveVisible || _dialogOpen || _pausedRecommendationsVisible
                || _playerUi.Drawer != PlayerDrawer.None || _media.Source == null) return;
            int delta = args.GetCurrentPoint(WatchView).Properties.MouseWheelDelta;
            if (delta == 0) return;
            args.Handled = true;
            _media.IsMuted = false;
            VolumeSlider.Value = Math.Max(0, Math.Min(100, VolumeSlider.Value + (delta > 0 ? 5 : -5)));
            UpdateVolumeLabel();
            ShowControls();
            ShowPlayerToast("音量 " + Math.Round(VolumeSlider.Value) + "%");
        }

        // → in the player with the controls hidden: a tap seeks +10 s, holding
        // it longer than 0.4 s plays at 2× until it is released.
        private bool HandleDesktopRightKeyDown(bool repeat)
        {
            var now = DateTimeOffset.UtcNow;
            if (!repeat || _rightKeyDownAt == null) { _rightKeyDownAt = now; _rightKeyBoost = false; return true; }
            if (!_rightKeyBoost && now - _rightKeyDownAt.Value >= TimeSpan.FromMilliseconds(400) && CanHoldPlaybackSpeed)
            {
                _rightKeyBoost = true;
                if (_playbackSpeed.Sample(1, true)) ApplyPlaybackSpeed();
                ShowPlayerToast("2x 倍速中", true);
            }
            return true;
        }

        private bool HandleDesktopRightKeyUp()
        {
            if (_rightKeyDownAt == null) return false;
            bool boosted = _rightKeyBoost;
            _rightKeyDownAt = null; _rightKeyBoost = false;
            if (boosted)
            {
                if (_playbackSpeed.Sample(0, CanHoldPlaybackSpeed)) ApplyPlaybackSpeed();
                else ResetTemporaryPlaybackSpeed();
                HidePlayerToast();
            }
            else { ShowControls(); Skip(10); }
            return true;
        }

        private bool HandleDesktopPlayerKeyUp(KeyRoutedEventArgs args)
        {
            if (HandleDesktopPanelKeyUp(args)) return true;
            if (!IsDesktop || !IsKeyboardOrigin(args) || args.Key != VirtualKey.Right) return false;
            return HandleDesktopRightKeyUp();
        }

        private DispatcherTimer _playerToastTimer;
        private void ShowPlayerToast(string text, bool sticky = false)
        {
            PlayerToastText.Text = text;
            PlayerToast.Visibility = Visibility.Visible;
            if (_playerToastTimer == null)
            {
                _playerToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
                _playerToastTimer.Tick += (s, e) => { _playerToastTimer.Stop(); if (!_rightKeyBoost) HidePlayerToast(); };
            }
            _playerToastTimer.Stop();
            if (!sticky) _playerToastTimer.Start();
        }
        private void HidePlayerToast() => PlayerToast.Visibility = Visibility.Collapsed;

        // One-time device-specific text for hints that were previously baked
        // into XAML. Controls addressed here all have x:Name; the ones inside
        // DataTemplate are handled in their container callbacks instead.
        private void ApplyStaticHints()
        {
            VolumeEditHintText.Text = ControlHints.VolumeEditHint;
            AutoNextCancelHintText.Text = ControlHints.AutoNextCancelHint;
            DanmakuSettingsHintText.Text = ControlHints.DanmakuSettingsHint;
            ReplyShortcutHintText.Text = ControlHints.ReplyShortcutHint;
            CommentShortcutHintText.Text = ControlHints.CommentShortcutHint;
            ReplyPlaceholderHint();
            WriteReplyCommentButton.Content = ControlHints.WriteReplyContent;
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(VolumeButton, ControlHints.VolumeAutomationName);
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(PlaybackSpeedButton, ControlHints.SpeedAutomationName);
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(PausedLikeButton, ControlHints.LikeAutomationName);
            PausedTabPrevKeyText.Text = ControlHints.PausedTabPrevKey;
            PausedTabNextKeyText.Text = ControlHints.PausedTabNextKey;
            // The footer chips are XAML defaults (the gamepad set), so every
            // host has to apply the current wording once — not only the PC
            // path in InitializeDesktop().
            ApplyFooterHints();
        }

        private void ReplyPlaceholderHint()
        {
            ReplyCommentInput.PlaceholderText = _replyComposerTarget == null
                ? ControlHints.ReplyPlaceholder
                : "回复 @" + _replyComposerTarget.Author + " · " + ControlHints.ReplyTargetInputSuffix;
        }

        // Footer chips follow the active input mode. The wording lives in
        // ControlHints; Xbox keyboard mode omits PC-only shortcuts.
        private void ApplyFooterHints()
        {
            var hints = (Footer.Children.FirstOrDefault() as StackPanel)?.Children.OfType<TextBlock>()
                .Where(text => !ReferenceEquals(text, StatusText)).ToList();
            if (hints == null) return;
            var wording = ControlHints.FooterHints;
            for (int index = 0; index < hints.Count; ++index)
            {
                if (index < wording.Length)
                {
                    hints[index].Text = wording[index];
                    hints[index].Visibility = Visibility.Visible;
                }
                else hints[index].Visibility = Visibility.Collapsed;
            }
        }
    }
}
