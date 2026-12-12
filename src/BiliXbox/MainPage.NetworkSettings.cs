using System;
using System.Threading.Tasks;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        private async Task ShowNetworkSettingsAsync()
        {
            if (_disposed || _dialogOpen) return;
            bool enabled = NetworkAccelerationSettings.Enabled;
            bool followSystemHdmi = HdmiOutputSettings.FollowSystem;
            bool social = SocialSettings.Enabled;
            PlaybackDiagnosticsLog.Record("network-settings-open enabled=" + enabled + " followSystemHdmi=" + followSystemHdmi);
            var panel = new StackPanel { Spacing = 12 };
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
            Button socialRow = null;
            string SocialLabel() => "社交功能（消息与私信）· " + (social ? "已开启" : "已关闭");
            socialRow = CreateTvPanelRow(SocialLabel(), () => { social = !social; socialRow.Content = SocialLabel(); });
            bool relay = RelayLink.Enabled, unpairRelay = false;
            Button relayRow = null, relayUnpairRow = null;
            string RelayLabel() => "DanmuDeck Relay 投屏 · " + (relay ? "接收已开启" : "接收已关闭");
            relayRow = CreateTvPanelRow(RelayLabel(), () => { relay = !relay; relayRow.Content = RelayLabel(); });
            string RelayUnpairLabel() => unpairRelay ? "取消与 DanmuDeck Relay 的配对 · 保存后生效" : "取消与" + RelayLink.RelayDeviceWord + "「" + RelayLink.PairedRelayName + "」的配对";
            if (RelayLink.IsPaired) relayUnpairRow = CreateTvPanelRow(RelayUnpairLabel(), () => { unpairRelay = !unpairRelay; relayUnpairRow.Content = RelayUnpairLabel(); });
            bool cast = CastReceiver.Enabled;
            Button castRow = null;
            string CastLabel() => "手机投屏 · " + (cast ? "已开启" : "已关闭");
            castRow = CreateTvPanelRow(CastLabel(), () => { cast = !cast; castRow.Content = CastLabel(); });
            bool phoneAccount = CastReceiver.PhoneAccountPlayback;
            Button phoneAccountRow = null;
            string PhoneAccountLabel() => "投屏使用手机账号取流 · " + (phoneAccount ? "已开启" : "已关闭");
            phoneAccountRow = CreateTvPanelRow(PhoneAccountLabel(), () => { phoneAccount = !phoneAccount; phoneAccountRow.Content = PhoneAccountLabel(); });
            bool openAppearance = false;
            var appearance = CreateTvPanelRow("外观与导航栏 · " + AppTheme.Label(AppTheme.Choice) + " ›", () => { openAppearance = true; FinishTvPanel(true); });
            var save = CreateTvPanelRow("保存", () => FinishTvPanel(true));
            var cancel = CreateTvPanelRow("取消", () => FinishTvPanel(false));
            panel.Children.Add(appearance);
            panel.Children.Add(new TextBlock
            {
                Text = "深色 / 浅色 / 跟随系统主题，调整顶部导航标签的顺序和显示，带界面预览。",
                FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(toggle);
            panel.Children.Add(new TextBlock
            {
                Text = "并发下载视频分段，尝试改善海外或慢速线路的缓冲。保存后重新打开视频生效。加速异常时会切回原生下载。",
                FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = "基于 Bilibili-thread-ripper 的 Range 下载方案 · MIT 许可",
                FontSize = 13, Opacity = .6, TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(hdmi);
            panel.Children.Add(new TextBlock
            {
                Text = "跟随系统设置：界面和所有视频都使用 Xbox 设置里的分辨率和刷新率，不同清晰度、帧率的视频由播放器缩放，不再切换 HDMI 模式；只有播放 HDR 视频时切到同分辨率的 HDR10，离开 HDR 视频约 8 秒后回到 SDR。按片源切换：每个视频切到最匹配的分辨率和帧率，每次切换电视会短暂黑屏。下一个视频起生效。",
                FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(socialRow);
            panel.Children.Add(new TextBlock
            {
                Text = "开启后，个人中心会出现「消息」：回复与 @、收到的赞、新增粉丝和私信，视频简介页也可以把视频分享给私信联系人。",
                FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap
            });
            if (RelayLink.Supported) panel.Children.Add(relayRow);
            if (RelayLink.Supported) panel.Children.Add(new TextBlock
            {
                Text = "在安卓手机或 Windows 电脑上安装 DanmuDeck Relay，点「添加设备」后，这里会自动弹出 6 位配对码。配对后在哔哩哔哩 App 里投屏到「我的小电视」，就会在这台设备上播放，手机可暂停、拖动和开关弹幕。Relay 需与本机在同一局域网，正式版 Xbox 也能用；截图也能经它传过去。当前：" + RelayStateText(),
                FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap
            });
            if (relayUnpairRow != null && RelayLink.Supported) panel.Children.Add(relayUnpairRow);
            if (LanFeaturesAvailable) panel.Children.Add(castRow);
            if (LanFeaturesAvailable) panel.Children.Add(new TextBlock
            {
                Text = "在手机哔哩哔哩 App 播放页点「投屏」，选择本机即可在这台" + (RelayLink.Supported ? "Xbox" : "电脑") + "上播放（视频、番剧和直播，带弹幕），手机可暂停、拖动进度和开关弹幕。手机和本机需在同一局域网。当前：" + CastReceiverStateText(),
                FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap
            });
            if (LanFeaturesAvailable) panel.Children.Add(phoneAccountRow);
            if (LanFeaturesAvailable) panel.Children.Add(new TextBlock
            {
                Text = "开启后，官方投屏时使用手机账号的画质和会员权限，由本机直接从 B站 CDN 取流，本机无需登录；手机切换的清晰度也按手机账号取流。手机的授权只在本次投屏中保存在内存里，不写入存储和日志；取流失败或投屏结束后改用本机账号。此功能使用 B站官方电视端的接口身份，属于非官方用法。",
                FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(save);
            panel.Children.Add(cancel);
            try
            {
                var rows = new System.Collections.Generic.List<Button> { appearance, toggle, hdmi, socialRow };
                if (RelayLink.Supported) rows.Add(relayRow);
                if (relayUnpairRow != null && RelayLink.Supported) rows.Add(relayUnpairRow);
                if (LanFeaturesAvailable) { rows.Add(castRow); rows.Add(phoneAccountRow); }
                rows.Add(save); rows.Add(cancel);
                if (!await ShowTvPanelAsync("设置", panel, rows, appearance) || _disposed) return;
                NetworkAccelerationSettings.Enabled = enabled;
                bool hdmiChanged = HdmiOutputSettings.FollowSystem != followSystemHdmi;
                HdmiOutputSettings.FollowSystem = followSystemHdmi;
                SocialSettings.Enabled = social;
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
                UpdateMessagesButton();
                if (social) _ = RefreshMessageUnreadAsync(true);
                PlaybackDiagnosticsLog.Record("network-settings-save enabled=" + enabled + " followSystemHdmi=" + followSystemHdmi);
                // Changing the policy outside playback hands the display
                // back to the system now instead of at the next video.
                if (hdmiChanged && !_watching) _ = ResetPlaybackDisplayAsync(true);
                if (openAppearance) { await ShowAppearanceSettingsAsync(); return; }
                SetStatus((enabled ? "网络加速已启用" : "网络加速已关闭") + "，HDMI 输出："
                    + (followSystemHdmi ? "跟随系统设置" : "按片源切换") + "。重新打开视频后生效。");
            }
            catch (Exception ex)
            {
                if (!_disposed) SetStatus("设置暂时无法保存：" + Friendly(ex));
            }
        }
    }
}
