using System;
using System.Collections.Generic;
using System.Linq;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    // 设置: 视频解码, 默认音轨 (audio passthrough) and 诊断日志.
    public sealed partial class MainPage
    {
        // Rows for the settings panel; the returned action saves the drafts.
        private Action AddPlaybackPreferenceRows(StackPanel panel, List<Button> rows)
        {
            var decoder = PlaybackPreferences.VideoDecoder;
            var audio = PlaybackPreferences.DefaultAudio;
            var codec = PlaybackPreferences.PreferredVideoCodec;
            if (codec.HasValue && !PlaybackPreferences.SelectableVideoCodecs.Contains(codec.Value)) codec = null;
            int panelOpacity = AppTheme.PanelOpacityIndex;
            Button decoderRow = null, audioRow = null, codecRow = null, opacityRow = null;
            var selectableCodecs = PlaybackPreferences.SelectableVideoCodecs;
            // 显示顺序按 AVC / HEVC / AV1；点击循环沿用原来的 HEVC → AV1 → AVC，
            // 并跳过设备不支持的编码。
            var displayCodecs = new[] { PlaybackVideoCodecPreference.Avc, PlaybackVideoCodecPreference.Hevc, PlaybackVideoCodecPreference.Av1 };
            var supportedCodecs = PlaybackVideoCodecs.DeviceCodecOrder.Where(value => selectableCodecs.Contains(value)).ToList();
            opacityRow = CreateTvPanelRow("", () =>
            {
                panelOpacity = (panelOpacity + 1) % AppTheme.PanelOpacityPercents.Length;
                opacityRow.Content = "播放页面板不透明度 · " + AppTheme.PanelOpacityPercents[panelOpacity] + "%";
            });
            opacityRow.Content = "播放页面板不透明度 · " + AppTheme.PanelOpacityPercents[panelOpacity] + "%";
            panel.Children.Add(opacityRow);
            panel.Children.Add(Note("评论区、画质、播放设置和弹幕设置面板的背景。数值越低越透明，能看到更多后面的画面；默认 90%。"));
            rows.Add(opacityRow);
            decoderRow = CreateTvPanelRow("", () =>
            {
                decoder = decoder == VideoDecoderChoice.System ? VideoDecoderChoice.Ffmpeg : VideoDecoderChoice.System;
                decoderRow.Content = "视频解码 · " + PlaybackPreferences.DecoderLabel(decoder);
            });
            decoderRow.Content = "视频解码 · " + PlaybackPreferences.DecoderLabel(decoder);
            audioRow = CreateTvPanelRow("", () =>
            {
                audio = audio == PlaybackAudioMode.Standard ? PlaybackAudioMode.Dolby : audio == PlaybackAudioMode.Dolby ? PlaybackAudioMode.HiRes : PlaybackAudioMode.Standard;
                audioRow.Content = "默认音轨 · " + PlaybackPreferences.AudioLabel(audio);
            });
            audioRow.Content = "默认音轨 · " + PlaybackPreferences.AudioLabel(audio);
            codecRow = CreateTvPanelRow("", () =>
            {
                int index = codec.HasValue ? supportedCodecs.IndexOf(codec.Value) : -1;
                codec = index + 1 < supportedCodecs.Count ? supportedCodecs[index + 1] : (PlaybackVideoCodecPreference?)null;
                codecRow.Content = "视频编码优先 · " + (codec.HasValue ? PlaybackVideoCodecs.Label(codec.Value) : "自动（按视频选择）");
            });
            codecRow.Content = "视频编码优先 · " + (codec.HasValue ? PlaybackVideoCodecs.Label(codec.Value) : "自动（按视频选择）");
            panel.Children.Add(decoderRow);
            panel.Children.Add(Note("系统硬解使用" + (DeviceLabel.IsDesktop ? "系统" : " Xbox ") + "自带的硬件解码器，兼容性和功耗最好。FFmpeg 硬解改用 FFmpeg 的 D3D11 GPU 解码，"
                + "可在个别视频花屏、绿边或无法打开时尝试；GPU 解码器不可用时自动回到系统硬解。杜比视界视频始终走专门的播放路径。"
                + "不提供纯软解：4K 和 HEVC 在主机 CPU 上无法流畅解码。下一个视频起生效。"));
            panel.Children.Add(audioRow);
            panel.Children.Add(Note("杜比音轨（E-AC-3，含全景声）以原始码流交给" + (DeviceLabel.IsDesktop ? "系统" : "主机") + "音频输出，应用内不解码。"
                + (DeviceLabel.IsDesktop ? "是否直通到功放由 Windows 声音设置和连接设备决定。"
                    : "要直通到功放或回音壁：在 Xbox 设置 > 常规 > 音量和音频输出 里把 HDMI 音频设为位流输出，位流格式选杜比全景声（家庭影院）或杜比数字，并在「高级」里允许位流直通。")
                + "视频没有杜比 / Hi-Res 音轨，或需要大会员而未登录时，自动用标准音轨。也可以在播放时的「画质」面板里单独切换。"));
            panel.Children.Add(codecRow);
            panel.Children.Add(Note("设备解码能力：" + string.Join("，",
                displayCodecs.Select(value => ShortVideoCodecName(value) + "：" + (selectableCodecs.Contains(value) ? "支持" : "不支持")))
                + "。"
                + "同一画质同时提供多种编码时优先用所选编码；没有该编码的视频源时优先用 H.264。"
                + "自动（默认）沿用原来的画质规则：4K/HDR 优先硬件 HEVC，其它优先 H.264。播放时也可以在「画质」面板里按当前视频单独切换。下一个视频起生效。"));
            rows.Add(decoderRow); rows.Add(audioRow); rows.Add(codecRow);
            return () =>
            {
                AppTheme.PanelOpacityIndex = panelOpacity;
                ApplyPlayerPanelOpacity();
                PlaybackPreferences.VideoDecoder = decoder;
                if (PlaybackPreferences.DefaultAudio != audio) _preferredAudioMode = audio;
                PlaybackPreferences.DefaultAudio = audio;
                _preferredVideoCodec = codec;
                PlaybackPreferences.PreferredVideoCodec = codec;
            };
        }

        // The volume button shows only a speaker icon; the level is its name.
        private void ShowVolumeOnButton(string name, string glyph)
        {
            VolumeIcon.Glyph = glyph;
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(VolumeButton, name);
            ToolTipService.SetToolTip(VolumeButton, name);
        }

        private void ApplyPlayerPanelOpacity()
        {
            var color = AppTheme.PanelBackground;
            foreach (var side in new Panel[] { SettingsSide, DanmakuSettingsSide, CommentSide, ReplySide })
                side.Background = new Windows.UI.Xaml.Media.SolidColorBrush(color);
        }

        // 诊断日志: the Store-build switch and the export row.
        private Action AddDiagnosticsRows(StackPanel panel, List<Button> rows)
        {
            bool logging = DiagnosticsSettings.UserLogging;
            Button loggingRow = null, exportRow = null;
            if (!AppVersionInfo.IsTestBuild)
            {
                loggingRow = CreateTvPanelRow("", () =>
                {
                    logging = !logging;
                    loggingRow.Content = "记录诊断日志 · " + (logging ? "已开启" : "已关闭");
                });
                loggingRow.Content = "记录诊断日志 · " + (logging ? "已开启" : "已关闭");
                panel.Children.Add(loggingRow);
                rows.Add(loggingRow);
            }
            var exportStatus = new TextBlock { FontSize = 16, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            exportRow = CreateTvPanelRow(RelayLink.Supported ? "导出诊断日志到 DanmuDeck Relay" : "导出诊断日志到「下载」文件夹", async () =>
            {
                exportStatus.Visibility = Visibility.Visible;
                exportStatus.Text = "正在打包日志…";
                string result = await ExportDiagnosticsLogAsync();
                if (!_disposed) exportStatus.Text = result;
            });
            panel.Children.Add(exportRow);
            panel.Children.Add(exportStatus);
            panel.Children.Add(Note((AppVersionInfo.IsTestBuild ? "测试版一直记录诊断日志。" : "遇到播放问题时先开启记录并保存，复现一次问题后再导出。")
                + "日志只含播放过程的技术信息（画质、编码、缓冲、错误码），不含账号、Cookie 和视频地址。"
                + (RelayLink.Supported ? "导出会打包成 zip 发到已配对的手机或电脑上的 DanmuDeck Relay（1.0.2 起），在它的「日志」里分享给开发者。" : "")));
            rows.Add(exportRow);
            return () =>
            {
                if (!AppVersionInfo.IsTestBuild && DiagnosticsSettings.UserLogging != logging)
                {
                    DiagnosticsSettings.UserLogging = logging;
                    if (logging) PlaybackDiagnosticsLog.Record("user-logging-on app=" + AppVersionInfo.ApplicationLabel);
                }
            };
        }

        private static TextBlock Note(string text) => new TextBlock { Text = text, FontSize = 16, Opacity = .75, TextWrapping = TextWrapping.Wrap };

        private static string ShortVideoCodecName(PlaybackVideoCodecPreference codec)
            => codec == PlaybackVideoCodecPreference.Hevc ? "HEVC"
                : codec == PlaybackVideoCodecPreference.Av1 ? "AV1" : "AVC";

        // The FFmpeg decoder runs on the split transport (video and audio as
        // separate streams). Dolby Vision keeps its own pipeline.
        private static bool PrefersFfmpegDecoder(PlaybackInfo playback)
            => PlaybackPreferences.VideoDecoder == VideoDecoderChoice.Ffmpeg && playback != null && !playback.IsDolbyVision && !playback.DolbyVisionHlgFfmpeg;
    }
}
