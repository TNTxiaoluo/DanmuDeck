using System;
using BiliXbox.Services;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BiliXbox
{
    // 投屏 through DanmuDeck Relay (Android or Windows; Services/RelayLink). Xbox only:
    // works on retail Xbox and in Store builds, the console only connects out to the relay.
    public sealed partial class MainPage
    {
        private RelayLink _relay;
        private bool _relayHooks;
        private Grid _relayPairingLayer;
        private DispatcherTimer _relayPairingTimeout;

        private async void StartRelayLink()
        {
            if (!_relayHooks)
            {
                _relayHooks = true;
                // Suspension closes sockets; a resumed or relaunched app reconnects on its own.
                Application.Current.Suspending += (s, e) => { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, StopRelayLink); };
                Application.Current.Resuming += (s, e) => { var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { StopRelayLink(); StartRelayLink(); }); };
                Window.Current.Activated += (s, e) => _relay?.SetForeground(e.WindowActivationState != CoreWindowActivationState.Deactivated);
                Window.Current.VisibilityChanged += (s, e) => { if (!e.Visible) _relay?.SetForeground(false); };
            }
            if (_disposed || _relay != null || !RelayLink.Enabled || !RelayLink.Supported) return;
            var link = new RelayLink(HandleCastCommandAsync, ReadCastStatus);
            link.PairingCodeShown += (code, name) => RunOnUi(() => ShowRelayPairingCode(code, name));
            link.PairingSucceeded += name => RunOnUi(() => { CloseRelayPairingCode(); SetStatus("已与" + RelayLink.RelayDeviceWord + "「" + name + "」配对，在哔哩哔哩 App 里投屏到「我的小电视」即可。"); });
            link.PairingClosed += reason => RunOnUi(() => { CloseRelayPairingCode(); if (!string.IsNullOrEmpty(reason)) SetStatus("配对没有完成：" + reason); });
            link.StateChanged += () => RunOnUi(OnRelayStateChanged);
            _relay = link;
            await link.StartAsync();
        }

        private void StopRelayLink()
        {
            var link = _relay; _relay = null;
            CloseRelayPairingCode();
            try { link?.Dispose(); } catch (Exception) { }
            OnRelayStateChanged();
        }

        private void RunOnUi(Action action)
        {
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (!_disposed) action(); });
        }

        private bool RelayOnline => _relay?.Online == true;

        // On Windows the phone would otherwise list this PC twice (local receiver + relay).
        private void OnRelayStateChanged()
        {
            if (_disposed) return;
            if (RelayOnline) { if (_cast != null) { PlaybackDiagnosticsLog.Record("cast-local-paused reason=relay-online"); StopCastReceiver(); } }
            else if (_cast == null && LanFeaturesAvailable && CastReceiver.Enabled) StartCastReceiver();
        }

        private string RelayStateText()
        {
            if (!RelayLink.Enabled) return "已关闭";
            if (!RelayLink.IsPaired) return "尚未配对";
            var link = _relay;
            string name = "「" + RelayLink.PairedRelayName + "」";
            if (link == null) return name + " · 未启动";
            return name + (link.Online ? " · 在线（" + link.RelayAddress + "）" : " · 离线") + (link.Failure.Length > 0 ? " · " + link.Failure : "");
        }

        // ------------------------------------------------------------ pairing code

        private void ShowRelayPairingCode(string code, string relayName)
        {
            CloseRelayPairingCode();
            var digits = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 14, Margin = new Thickness(0, 28, 0, 28) };
            foreach (char c in code)
                digits.Children.Add(new Border
                {
                    Width = 92, Height = 120, CornerRadius = new CornerRadius(16),
                    Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                    Child = new TextBlock
                    {
                        Text = c.ToString(), FontSize = 84, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    }
                });
            var card = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 860 };
            card.Children.Add(new TextBlock { Text = "配对 DanmuDeck Relay", FontSize = 34, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center });
            card.Children.Add(new TextBlock
            {
                Text = "「" + relayName + "」请求配对" + (RelayLink.Platform == "xbox" ? "这台 Xbox" : "这台电脑"),
                FontSize = 20, Opacity = .8, Foreground = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0)
            });
            card.Children.Add(digits);
            card.Children.Add(new TextBlock
            {
                Text = "在 DanmuDeck Relay 里输入这 6 位数字", FontSize = 24, Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap
            });
            card.Children.Add(new TextBlock
            {
                Text = "配对成功后会自动关闭 · 按 B 取消", FontSize = 16, Opacity = .6, Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0)
            });
            var panel = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x20, 0x22, 0x28)), CornerRadius = new CornerRadius(28),
                Padding = new Thickness(56, 40, 56, 40), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = card
            };
            var layer = new Grid { Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)), Margin = new Thickness(-52, -28, -52, -12) };
            Grid.SetRowSpan(layer, 3);
            Canvas.SetZIndex(layer, 10000);
            layer.Children.Add(panel);
            Root.Children.Add(layer);
            _relayPairingLayer = layer;
            _relayPairingTimeout = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
            _relayPairingTimeout.Tick += (s, e) => CancelRelayPairing();
            _relayPairingTimeout.Start();
            PlaybackDiagnosticsLog.Record("relay-pairing-dialog-open");
        }

        private void CloseRelayPairingCode()
        {
            _relayPairingTimeout?.Stop();
            _relayPairingTimeout = null;
            var layer = _relayPairingLayer; _relayPairingLayer = null;
            if (layer != null) Root.Children.Remove(layer);
        }

        private void CancelRelayPairing()
        {
            CloseRelayPairingCode();
            _relay?.CancelPairing();
        }

        // B / Esc dismisses the code (checked before any other key handling).
        private bool HandleRelayPairingKey(VirtualKey key)
        {
            if (_relayPairingLayer == null) return false;
            if (key == VirtualKey.GamepadB || key == VirtualKey.Escape || key == VirtualKey.NavigationCancel) { CancelRelayPairing(); return true; }
            return false;
        }
    }
}
