using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        // 设置: a short list of modules; A opens one, and closing it returns
        // here with the same module focused. B on the list closes 设置.
        private async Task ShowNetworkSettingsAsync()
        {
            if (_disposed || _dialogOpen) return;
            PlaybackDiagnosticsLog.Record("network-settings-open enabled=" + NetworkAccelerationSettings.Enabled + " followSystemHdmi=" + HdmiOutputSettings.FollowSystem);
            var modules = new List<KeyValuePair<string, Func<Task>>>
            {
                new KeyValuePair<string, Func<Task>>("外观与导航栏", ShowAppearanceSettingsAsync),
                new KeyValuePair<string, Func<Task>>("屏保", ShowScreenSaverSettingsAsync),
                new KeyValuePair<string, Func<Task>>("播放与网络", ShowPlaybackSettingsAsync)
            };
            if (RelayLink.Supported || LanFeaturesAvailable)
                modules.Add(new KeyValuePair<string, Func<Task>>("投屏与中转", ShowCastSettingsAsync));
            modules.Add(new KeyValuePair<string, Func<Task>>("消息与诊断", ShowOtherSettingsAsync));
            int focus = 0;
            while (!_disposed)
            {
                var panel = new StackPanel { Spacing = 12 };
                var rows = new List<Button>();
                int chosen = -1;
                for (int index = 0; index < modules.Count; ++index)
                {
                    int value = index;
                    var row = CreateTvPanelRow(modules[index].Key + " ›", () => { chosen = value; FinishTvPanel(true); });
                    panel.Children.Add(row);
                    panel.Children.Add(Note(ModuleSummary(modules[index].Key)));
                    rows.Add(row);
                }
                if (!await ShowTvPanelAsync("设置", panel, rows, rows[Math.Min(focus, rows.Count - 1)]) || _disposed || chosen < 0) return;
                focus = chosen;
                try { await modules[chosen].Value(); }
                catch (Exception ex) { if (!_disposed) SetStatus("设置暂时无法保存：" + Friendly(ex)); return; }
            }
        }

        private string ModuleSummary(string module)
        {
            switch (module)
            {
                case "外观与导航栏": return "深色 / 浅色主题、浅色压暗层、强调色，导航标签的顺序和显示。当前：" + AppTheme.Label(AppTheme.Choice);
                case "屏保": return "闲置一段时间后显示时钟和封面，减少静止画面烧屏。当前：" + ScreenSaverSettings.DelayLabel(ScreenSaverSettings.DelayMinutes);
                case "播放与网络": return "播放页面板不透明度、视频解码、默认音轨（杜比直通）、网络加速、HDMI 输出。";
                case "投屏与中转": return (RelayLink.Supported ? "DanmuDeck Relay 配对与接收" : "") + (RelayLink.Supported && LanFeaturesAvailable ? "、" : "")
                    + (LanFeaturesAvailable ? "手机投屏、投屏使用手机账号取流" : "") + "。";
                default: return "社交功能（消息与私信），诊断日志的记录与导出。";
            }
        }

        // A module panel ends with 保存 / 取消; true when saved.
        private async Task<bool> ShowSettingsModuleAsync(string title, StackPanel panel, List<Button> rows)
        {
            var save = CreateTvPanelRow("保存", () => FinishTvPanel(true));
            var cancel = CreateTvPanelRow("取消", () => FinishTvPanel(false));
            panel.Children.Add(save); panel.Children.Add(cancel);
            rows.Add(save); rows.Add(cancel);
            return await ShowTvPanelAsync(title, panel, rows, rows[0]) && !_disposed;
        }

        private async Task ShowPlaybackSettingsAsync()
        {
            bool enabled = NetworkAccelerationSettings.Enabled;
            bool followSystemHdmi = HdmiOutputSettings.FollowSystem;
            // Codec detection blocks on hardware queries; do it off the UI thread.
            await PlaybackPreferences.SelectableVideoCodecsAsync();
            if (_disposed) return;
            var panel = new StackPanel { Spacing = 12 };
            var rows = new List<Button>();
            var savePlayback = AddPlaybackPreferenceRows(panel, rows);
            Button toggle = null;
            string ToggleLabel() => "网络加速 · 测试版 · " + (enabled ? "已启用" : "已关闭");
            toggle = CreateTvPanelRow(ToggleLabel(), () =>
            {
                enabled = !enabled;
                toggle.Content = ToggleLabel();
                PlaybackDiagnosticsLog.Record("network-settings-draft enabled=" + enabled + " inputArmed=True");
            });
            Button hdmi = null;
            string HdmiLabel() => "HDMI 输出 · " + (followSystemHdmi ? "跟随系统设置（推荐）" : "按片源切换");
            hdmi = CreateTvPanelRow(HdmiLabel(), () =>
            {
                followSystemHdmi = !followSystemHdmi;
                hdmi.Content = HdmiLabel();
            });
            panel.Children.Add(toggle);
            panel.Children.Add(Note("并发下载视频分段，尝试改善海外或慢速线路的缓冲。保存后重新打开视频生效。加速异常时会切回原生下载。"));
            panel.Children.Add(new TextBlock
            {
                Text = "基于 Bilibili-thread-ripper 的 Range 下载方案 · MIT 许可",
                FontSize = 13, Opacity = .6, TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(hdmi);
            panel.Children.Add(Note(DeviceLabel.HdmiFollowNotice));
            rows.Add(toggle); rows.Add(hdmi);
            if (!await ShowSettingsModuleAsync("播放与网络", panel, rows)) return;
            savePlayback();
            NetworkAccelerationSettings.Enabled = enabled;
            bool hdmiChanged = HdmiOutputSettings.FollowSystem != followSystemHdmi;
            HdmiOutputSettings.FollowSystem = followSystemHdmi;
            PlaybackDiagnosticsLog.Record("network-settings-save enabled=" + enabled + " followSystemHdmi=" + followSystemHdmi
                + " decoder=" + PlaybackPreferences.VideoDecoder + " audio=" + PlaybackPreferences.DefaultAudio);
            // Changing the policy outside playback hands the display
            // back to the system now instead of at the next video.
            if (hdmiChanged && !_watching) _ = ResetPlaybackDisplayAsync(true);
            SetStatus("播放设置已保存，重新打开视频后生效。");
        }

        private async Task ShowCastSettingsAsync()
        {
            var panel = new StackPanel { Spacing = 12 };
            var rows = new List<Button>();
            bool relay = RelayLink.Enabled, unpairRelay = false;
            Button relayRow = null, relayUnpairRow = null;
            string RelayLabel() => "DanmuDeck Relay 投屏 · " + (relay ? "接收已开启" : "接收已关闭");
            relayRow = CreateTvPanelRow(RelayLabel(), () => { relay = !relay; relayRow.Content = RelayLabel(); _refreshRelaySettings?.Invoke(); });
            string RelayUnpairLabel() => unpairRelay ? "取消与 DanmuDeck Relay 的配对 · 保存后生效" : "取消与" + RelayLink.RelayDeviceWord + "「" + RelayLink.PairedRelayName + "」的配对";
            if (RelayLink.Supported) relayUnpairRow = CreateTvPanelRow(RelayUnpairLabel(), () => { unpairRelay = !unpairRelay; relayUnpairRow.Content = RelayUnpairLabel(); _refreshRelaySettings?.Invoke(); });
            bool cast = CastReceiver.Enabled;
            Button castRow = null;
            string CastLabel() => "手机投屏 · " + (cast ? "已开启" : "已关闭");
            castRow = CreateTvPanelRow(CastLabel(), () => { cast = !cast; castRow.Content = CastLabel(); });
            bool phoneAccount = CastReceiver.PhoneAccountPlayback;
            Button phoneAccountRow = null;
            string PhoneAccountLabel() => "投屏使用手机账号取流 · " + (phoneAccount ? "已开启" : "已关闭");
            phoneAccountRow = CreateTvPanelRow(PhoneAccountLabel(), () => { phoneAccount = !phoneAccount; phoneAccountRow.Content = PhoneAccountLabel(); });
            if (RelayLink.Supported)
            {
                panel.Children.Add(relayRow);
                rows.Add(relayRow);
                AddManualRelayControls(panel, rows, relayRow, () => relay && !unpairRelay, () =>
                {
                    relayUnpairRow.Visibility = RelayLink.IsPaired ? Visibility.Visible : Visibility.Collapsed;
                    relayUnpairRow.Content = RelayUnpairLabel();
                });
                panel.Children.Add(relayUnpairRow);
                rows.Add(relayUnpairRow);
            }
            if (LanFeaturesAvailable)
            {
                panel.Children.Add(castRow);
                panel.Children.Add(Note(DeviceLabel.CastNotice + CastReceiverStateText()));
                panel.Children.Add(phoneAccountRow);
                panel.Children.Add(Note(DeviceLabel.CastPhoneAccountNotice));
                rows.Add(castRow); rows.Add(phoneAccountRow);
            }
            bool saved;
            try { saved = await ShowSettingsModuleAsync("投屏与中转", panel, rows); }
            finally
            {
                _refreshRelaySettings = null;
                _relay?.StopScan();
                _relay?.CancelManualConnect();
            }
            if (!saved) return;
            CastReceiver.PhoneAccountPlayback = phoneAccount;
            if (!phoneAccount) _api.CastGrant = null;
            if (unpairRelay) { _relay?.Unpair(); RelayLink.ForgetPairing(); }
            if (RelayLink.Enabled != relay)
            {
                RelayLink.Enabled = relay;
                StopRelayLink();
                if (relay) StartRelayLink();
            }
            if (LanFeaturesAvailable && CastReceiver.Enabled != cast)
            {
                CastReceiver.Enabled = cast;
                StopCastReceiver();
                if (cast) StartCastReceiver();
            }
            SetStatus("投屏设置已保存。");
        }

        private async Task ShowOtherSettingsAsync()
        {
            bool social = SocialSettings.Enabled;
            var panel = new StackPanel { Spacing = 12 };
            var rows = new List<Button>();
            Button socialRow = null;
            string SocialLabel() => "社交功能（消息与私信）· " + (social ? "已开启" : "已关闭");
            socialRow = CreateTvPanelRow(SocialLabel(), () => { social = !social; socialRow.Content = SocialLabel(); });
            panel.Children.Add(socialRow);
            panel.Children.Add(Note("开启后，个人中心会出现「消息」：回复与 @、收到的赞、新增粉丝和私信，视频简介页也可以把视频分享给私信联系人。"));
            rows.Add(socialRow);
            var saveDiagnostics = AddDiagnosticsRows(panel, rows);
            if (!await ShowSettingsModuleAsync("消息与诊断", panel, rows)) return;
            saveDiagnostics();
            SocialSettings.Enabled = social;
            UpdateMessagesButton();
            if (social) _ = RefreshMessageUnreadAsync(true);
            SetStatus("设置已保存。");
        }
    }
}
