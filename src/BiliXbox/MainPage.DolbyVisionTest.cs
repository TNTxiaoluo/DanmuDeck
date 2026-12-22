using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    // Test builds only: search "dvtest" (optionally followed by an HTTPS MP4
    // address) to play a Dolby Vision sample outside Bilibili. It answers
    // whether the Xbox pipeline accepts Profile 8 as Dolby Vision at all.
    public sealed partial class MainPage
    {
        private const string DolbyProfile81SampleUrl =
            "https://media.developer.dolby.com/DolbyVision_Atmos/mp4/P81_GlassBlowing2_1920x1080%4059.94fps_15200kbps_fmp4.mp4";

        private static bool TryParseDolbyVisionTest(string query, out string url)
        {
            url = null;
            if (!AppVersionInfo.IsTestBuild || query == null) return false;
            var parts = query.Trim().Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !string.Equals(parts[0], "dvtest", StringComparison.OrdinalIgnoreCase)) return false;
            url = parts.Length > 1 && parts[1].StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? parts[1].Trim() : DolbyProfile81SampleUrl;
            return true;
        }

        // Test builds: "dv84 18" keeps the HLG tag, "dv84 14" / "dv84 16"
        // rewrites it to BT.2020 / PQ for the next Profile 8.4 playback; the
        // command also re-enables the 8.4 real Dolby Vision experiment.
        // "dv84 rpu" keeps the HLG tag and asks the system decoder to forward
        // the RPU to the Dolby Vision renderer; "dv84 off" ends all of these.
        private bool TrySetDolbyVisionHlgTarget(string query)
        {
            if (!AppVersionInfo.IsTestBuild || query == null) return false;
            var parts = query.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int target;
            if (parts.Length == 2 && string.Equals(parts[0], "dv84", StringComparison.OrdinalIgnoreCase))
            {
                bool rpu = string.Equals(parts[1], "rpu", StringComparison.OrdinalIgnoreCase);
                if (rpu || string.Equals(parts[1], "off", StringComparison.OrdinalIgnoreCase))
                {
                    BilibiliClient.DolbyVisionRpuForwardEnabled = rpu;
                    BilibiliClient.DolbyVisionHlgOutputEnabled = false;
                    PlaybackDiagnosticsLog.Record("dv84-command rpu=" + rpu);
                    SetStatus(rpu ? "8.4 杜比视界试验：RPU 转发已开启（保留 HLG），重新打开视频生效；重启应用后恢复默认。"
                        : "8.4 杜比视界试验已关闭，恢复默认播放方式，重新打开视频生效。");
                    return true;
                }
            }
            if (parts.Length != 2 || !string.Equals(parts[0], "dv84", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(parts[1], out target) || (target != 14 && target != 16 && target != 18)) return false;
            BilibiliClient.DolbyVisionHlgTransferTarget = target;
            BilibiliClient.DolbyVisionHlgOutputEnabled = true;
            BilibiliClient.DolbyVisionRpuForwardEnabled = false;
            SetStatus("8.4 杜比视界试验：传输特性设为 " + target + (target == 18 ? "（保留 HLG）" : target == 14 ? "（改写为 BT.2020）" : "（改写为 PQ）") + "，重新打开视频生效。");
            return true;
        }

        private async Task ShowDolbyVisionTestAsync(string url)
        {
            if (_disposed || _dialogOpen) return;
            int mode = 0;
            var panel = new StackPanel { Spacing = 8 };
            var rows = new List<Button>();
            panel.Children.Add(new TextBlock { Text = "样片：" + Uri.UnescapeDataString(url.Substring(url.LastIndexOf('/') + 1)), TextWrapping = TextWrapping.Wrap, FontSize = 15, Opacity = 0.8 });
            foreach (var option in new[]
            {
                new KeyValuePair<int, string>(1, "方式 1：杜比视界输出（样本改为 dvh1/dvhe，保留 dvvC）"),
                new KeyValuePair<int, string>(2, "方式 2：杜比视界输出（再把 dvvC 改名 dvcC）"),
                new KeyValuePair<int, string>(3, "对照 A：HDR10 输出（隐藏杜比视界配置，现在的做法）"),
                new KeyValuePair<int, string>(4, "对照 B：HDR10 输出（文件不做任何改写）")
            })
            {
                int value = option.Key;
                var row = CreateTvPanelRow(option.Value, () => { mode = value; FinishTvPanel(true); }, wrap: true);
                row.HorizontalAlignment = HorizontalAlignment.Stretch;
                rows.Add(row); panel.Children.Add(row);
            }
            if (!await ShowTvPanelAsync("杜比视界样片测试", panel, rows, rows[0]) || mode == 0 || _disposed) return;
            await PlayDolbyVisionSampleAsync(url, mode);
        }

        private static string DescribeVideoTrack(MediaPlaybackItem item)
        {
            try
            {
                if (item == null || item.VideoTracks.Count == 0) return "没有视频轨";
                var props = item.VideoTracks[0].GetEncodingProperties();
                var text = new System.Text.StringBuilder();
                text.Append("Subtype=").Append(props.Subtype).Append(" ProfileId=").Append(props.ProfileId)
                    .Append(' ').Append(props.Width).Append('×').Append(props.Height);
                int count = 0;
                foreach (var pair in props.Properties)
                {
                    if (++count > 40) break;
                    string value = pair.Value is byte[] bytes ? "bytes[" + bytes.Length + "]" : Convert.ToString(pair.Value, CultureInfo.InvariantCulture);
                    PlaybackDiagnosticsLog.Record("dv-sample property " + pair.Key + "=" + value);
                }
                text.Append(" 属性 ").Append(props.Properties.Count).Append(" 项（详见日志）");
                return text.ToString();
            }
            catch (Exception ex) { return "读取失败 " + ex.HResult.ToString("X8"); }
        }

        private async Task PlayDolbyVisionSampleAsync(string url, int mode)
        {
            var light = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF2, 0xF2, 0xF7));
            var status = new TextBlock { FontSize = 16, TextWrapping = TextWrapping.Wrap, Foreground = light };
            var element = new MediaPlayerElement { AreTransportControlsEnabled = false, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform, Height = 540 };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(status); content.Children.Add(element);
            var lines = new List<string>();
            void Report(string line)
            {
                lines.Add(line); if (lines.Count > 7) lines.RemoveAt(0);
                status.Text = string.Join("\n", lines);
                PlaybackDiagnosticsLog.Record("dv-sample mode=" + mode + " " + line);
            }

            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN;
            TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            var owner = new CancellationTokenSource();
            MediaPlayer player = null;
            HttpRandomAccessStream stream = null;
            var ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            try
            {
                var shown = ShowTvPanelAsync("杜比视界样片测试 · 方式 " + mode + " · B 结束", content, new List<Button>());
                try
                {
                    Report("正在打开样片…");
                    stream = await HttpRandomAccessStream.OpenAsync(new Uri(url), owner.Token);
                    var prefix = await stream.ReadPrefixAsync(owner.Token);
                    var boxes = DolbyVisionBaseLayer.FindConfigBoxTypes(prefix);
                    long entry = DolbyVisionBaseLayer.FindHevcSampleEntryType(prefix);
                    Report("文件大小 " + (stream.Size / 1048576) + " MB · 杜比视界配置框 " + boxes.Count + " 个 · HEVC 样本描述 " + (entry >= 0 ? "已找到" : "未找到"));
                    if (mode == 1 || mode == 2)
                    {
                        if (entry < 0) { Report("未找到 HEVC 样本描述，无法改写，测试停止。"); await shown; return; }
                        bool hev1 = prefix[entry + 1] == (byte)'e';
                        stream.PatchBytes((ulong)entry, hev1 ? DolbyVisionBaseLayer.DvheType : DolbyVisionBaseLayer.Dvh1Type);
                        if (mode == 2) foreach (var offset in boxes) stream.PatchBytes((ulong)offset, DolbyVisionBaseLayer.DvcCType);
                        Report("已改写：" + (hev1 ? "hev1→dvhe" : "hvc1→dvh1") + (mode == 2 ? "，dvvC→dvcC" : "，保留 dvvC"));
                    }
                    else if (mode == 3)
                    {
                        foreach (var offset in boxes) stream.PatchBytes((ulong)offset, DolbyVisionBaseLayer.FreeType);
                        Report("已隐藏杜比视界配置框，按 HDR10 基础层播放。");
                    }
                    else Report("文件不做改写。");

                    var info = new PlaybackInfo
                    {
                        QualityId = mode <= 2 ? 126 : 125, SourceQualityId = mode <= 2 ? 126 : 125, Quality = "样片",
                        IsDolbyVision = mode <= 2, IsHdr10 = mode > 2, Hdr10DisplayVerified = true, FourKDisplayVerified = true,
                        VideoWidth = 1920, VideoHeight = 1080, VideoFrameRate = 59.94, VideoFrameRateProbe = 59.94, VideoBitsPerChannel = 10
                    };
                    bool display = await PlaybackDisplay.PrepareAsync(info, owner.Token);
                    Report("HDMI：" + (display ? "已就绪 " + PlaybackDisplay.Diagnostic : "失败 " + PlaybackDisplay.FailureReason)
                        + " · 杜比视界输出=" + PlaybackDisplay.DolbyVisionActive + " · HDR10=" + PlaybackDisplay.Hdr10Active);

                    player = new MediaPlayer { AutoPlay = true };
                    var dispatcher = Dispatcher;
                    var item = new MediaPlaybackItem(MediaSource.CreateFromStream(stream, "video/mp4"));
                    int stalls = 0; var clock = System.Diagnostics.Stopwatch.StartNew();
                    player.MediaOpened += (s, e) => { var _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        Report("媒体已打开 · 原生尺寸 " + s.PlaybackSession.NaturalVideoWidth + "×" + s.PlaybackSession.NaturalVideoHeight);
                        Report("系统识别的视频格式：" + DescribeVideoTrack(item));
                    }); };
                    player.PlaybackSession.BufferingStarted += (s, e) => { var _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    { ++stalls; Report("卡顿 #" + stalls + " · 第 " + clock.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " 秒 · 位置 "
                        + s.Position.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)); }); };
                    player.MediaFailed += (s, e) => { var _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        Report("媒体失败 · " + e.Error + " · hresult=" + (e.ExtendedErrorCode?.HResult.ToString("X8") ?? "none"))); };
                    element.SetMediaPlayer(player);
                    player.Source = item;
                    ticker.Tick += (s, e) =>
                    {
                        if (player == null) return;
                        try
                        {
                            var session = player.PlaybackSession;
                            Report("状态 " + session.PlaybackState + " · 位置 " + session.Position.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                                + " 秒 · 杜比视界输出=" + PlaybackDisplay.DolbyVisionActive);
                        }
                        catch (Exception) { }
                    };
                    ticker.Start();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Report("测试出错：" + Friendly(ex) + " · hresult=" + ex.HResult.ToString("X8")); }
                await shown;
            }
            finally
            {
                ticker.Stop();
                owner.Cancel();
                try { element.SetMediaPlayer(null); } catch (Exception) { }
                try { player?.Pause(); player?.Dispose(); } catch (Exception) { }
                try { stream?.Dispose(); } catch (Exception) { }
                owner.Dispose();
                TvPanelBox.Width = width;
                TvPanelBox.HorizontalAlignment = alignment;
                try { await ResetPlaybackDisplayAsync(true); } catch (Exception) { }
            }
        }
    }
}
