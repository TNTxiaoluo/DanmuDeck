using System;
using System.Collections.Generic;
using System.Threading.Tasks;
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
        private Action _refreshRelaySettings;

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
            void IfCurrent(Action action) => RunOnUi(() => { if (_relay == link) action(); });
            link.PairingCodeShown += (code, name) => IfCurrent(() => ShowRelayPairingCode(code, name));
            link.PairingSucceeded += name => IfCurrent(() => { CloseRelayPairingCode(); SetStatus("已与" + RelayLink.RelayDeviceWord + "「" + name + "」配对，在哔哩哔哩 App 里投屏到「我的小电视」即可。"); });
            link.PairingClosed += reason => IfCurrent(() => { CloseRelayPairingCode(); if (!string.IsNullOrEmpty(reason)) SetStatus("配对没有完成：" + reason); });
            link.StateChanged += () => IfCurrent(OnRelayStateChanged);
            _relay = link;
            await link.StartAsync();
            if (RetailSimulation.ScanOnStart && !RelayLink.IsPaired && _relay == link) link.StartPairingScan();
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
            _refreshRelaySettings?.Invoke();
            if (RelayOnline) { if (_cast != null) { PlaybackDiagnosticsLog.Record("cast-local-paused reason=relay-online"); StopCastReceiver(); } }
            else if (_cast == null && LanFeaturesAvailable && CastReceiver.Enabled) StartCastReceiver();
        }

        private string RelayStateText()
        {
            if (!RelayLink.Enabled) return "已关闭";
            var link = _relay;
            if (link == null) return "中转接收未启动";
            if (link.Online) return "已连接「" + RelayLink.PairedRelayName + "」 · " + link.RelayAddress;
            if (link.ScanStatus.Length > 0) return link.ScanStatus;
            string stage = link.ConnectionStage;
            if (stage.Length > 0) return stage;
            if (link.Failure.Length > 0) return link.Failure;
            if (link.DiscoveryFailure.Length > 0) return link.DiscoveryFailure;
            return RelayLink.IsPaired ? "「" + RelayLink.PairedRelayName + "」离线 · 等待重连" : "尚未配对 · 等待发现中转";
        }

        private void AddManualRelayControls(StackPanel panel, List<Button> rows, Button relayRow, Func<bool> enabled, Action refreshPairing)
        {
            string address = RelayLink.LastPairedAddress;
            bool pending = false;
            var input = new Grid();
            var status = new TextBlock { FontSize = 17, TextWrapping = TextWrapping.Wrap };
            Button edit = null, connect = null, scan = null;
            edit = CreateTvPanelRow("手动连接中转", () => { _ = EditAsync(); });
            connect = CreateTvPanelRow("连接", () => { _ = ConnectAsync(); });
            scan = CreateTvPanelRow("扫描局域网中转", () =>
            {
                if (_relay?.Scanning == true) _relay.StopScan(); else _relay?.StartPairingScan();
                Refresh();
            });
            input.Children.Add(edit);
            panel.Children.Add(new TextBlock { Text = DeviceLabel.RelayNotice, FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(status);
            panel.Children.Add(scan);
            panel.Children.Add(input);
            panel.Children.Add(connect);
            rows.Add(scan);
            rows.Add(edit);
            rows.Add(connect);

            void Refresh()
            {
                refreshPairing();
                bool show = enabled() && RelayLink.Enabled && !RelayOnline;
                var focused = Windows.UI.Xaml.Input.FocusManager.GetFocusedElement();
                if (!show && (focused == edit || focused == connect || focused == scan)) FocusGamepadControl(relayRow);
                edit.IsEnabled = show && !pending;
                scan.IsEnabled = show && !pending;
                scan.Visibility = input.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                scan.Content = _relay?.Scanning == true ? "停止扫描" : "扫描局域网中转";
                connect.Visibility = show && address.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                connect.Content = pending ? "取消连接" : "连接 " + address;
                status.Text = enabled() != RelayLink.Enabled ? "请保存设置使更改生效。" : RelayStateText();
            }
            _refreshRelaySettings = Refresh;
            // Opening the settings is the "add relay" moment on the console:
            // look for a relay right away (outbound TCP, works on retail).
            if (enabled() && RelayLink.Enabled && !RelayOnline) _relay?.StartPairingScan();
            Refresh();

            async Task EditAsync()
            {
                if (pending || _activeInlineTextInput != null) return;
                var editor = new TextBox
                {
                    Text = address, PlaceholderText = "中转 IPv4，例如 192.168.1.20", MaxLength = 64,
                    FontSize = 20, MinHeight = 56, Padding = new Thickness(16, 10, 16, 10),
                    IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
                };
                input.Children.Add(editor);
                edit.Visibility = Visibility.Collapsed;
                bool submit;
                try { submit = await ShowInlineTextInputAsync(editor, true); }
                finally
                {
                    input.Children.Remove(editor);
                    edit.Visibility = Visibility.Visible;
                    // The native keyboard can consume the remote's confirm release.
                    _tvPanelGate?.KeyUp();
                }
                if (!IsTvPanelOpen || _disposed || _refreshRelaySettings != Refresh) return;
                address = editor.Text.Trim();
                Refresh();
                if (RelayOnline) { FocusGamepadControl(relayRow); return; }
                FocusGamepadControl(address.Length > 0 ? connect : edit);
                if (submit && address.Length > 0 && _relayPairingLayer == null) await ConnectAsync();
            }

            async Task ConnectAsync()
            {
                var link = _relay;
                if (link == null || !enabled()) { Refresh(); return; }
                if (pending) { link.CancelManualConnect(); return; }
                if (!RelayProtocol.IsLanAddress(address))
                {
                    status.Text = "请填写局域网 IPv4，例如 192.168.1.20，不带端口。";
                    FocusGamepadControl(edit);
                    status.StartBringIntoView();
                    return;
                }
                pending = true;
                Refresh();
                string error;
                try { error = await link.ConnectManualAsync(address); }
                catch (Exception ex) { error = "连接失败（" + ex.HResult.ToString("X8") + "），请重试。"; }
                finally { pending = false; }
                if (_disposed || _refreshRelaySettings != Refresh || _relay != link) return;
                Refresh();
                if (error != null) status.Text = error;
                status.StartBringIntoView();
            }
        }

        // ------------------------------------------------------------ pairing code

        private void ShowRelayPairingCode(string code, string relayName)
        {
            _activeInlineTextInput?.Cancel();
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
                Text = "「" + relayName + "」请求配对这台 Xbox",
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
            _lastBack = DateTimeOffset.UtcNow;
            CloseRelayPairingCode();
            _relay?.CancelPairing();
        }

        // The code covers a live settings panel. Never send A or navigation
        // through to the controls beneath it.
        private bool HandleRelayPairingKey(VirtualKey key)
        {
            if (_relayPairingLayer == null) return false;
            if (key == VirtualKey.GamepadB || key == VirtualKey.Escape || key == VirtualKey.NavigationCancel) CancelRelayPairing();
            return true;
        }
    }
}
