using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using FFmpegInteropX;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        // In-app screenshot (the console's Share button does not capture apps).
        // View takes a screenshot. During playback the video is paused, the
        // current frame is decoded again at source resolution (the player's
        // own surface cannot be read back), HDR is tone-mapped to SDR, and the
        // danmaku and subtitles are drawn over it. Elsewhere the page itself is
        // captured. The result is kept in LocalState\Screenshots and offered to
        // a phone on the same LAN through a QR code while the dialog is open.
        private const double ScreenshotMaximumWidth = 3840, ScreenshotMaximumHeight = 2160;
        private static readonly TimeSpan ScreenshotExactFrameBudget = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan ScreenshotKeyframeBudget = TimeSpan.FromSeconds(10);
        private bool _capturingScreenshot;
        private DateTimeOffset _lastScreenshotKey = DateTimeOffset.MinValue;

        private sealed class ScreenshotResult
        {
            internal byte[] Png;
            internal int Width, Height;
            internal string FileName;
            internal Windows.Storage.StorageFile File;
            internal string Notice = "";
        }

        private sealed class GrabbedFrame
        {
            internal byte[] Bgra;
            internal int Width, Height, DisplayWidth;
            internal bool Exact;
        }

        private bool HandleScreenshotKey(VirtualKey key, bool repeat)
        {
            // F12 is the keyboard shortcut on Windows PCs only.
            if (key != VirtualKey.GamepadView && key != VirtualKey.NavigationView && !(key == VirtualKey.F12 && IsDesktop)) return false;
            // A View press can arrive as both the gamepad and the navigation key.
            var now = DateTimeOffset.UtcNow;
            if (repeat || _capturingScreenshot || now - _lastScreenshotKey < TimeSpan.FromMilliseconds(700)) return true;
            _lastScreenshotKey = now;
            _ = CaptureScreenshotAsync();
            return true;
        }

        private bool ScreenshotCapturesPlayback => _watching && !_creatorVisible && !_libraryVisible
            && WatchView.Visibility == Visibility.Visible && _playback != null && _media.Source != null;

        private async Task CaptureScreenshotAsync()
        {
            if (_disposed || _dialogOpen || _capturingScreenshot) return;
            _capturingScreenshot = true;
            bool resume = false;
            try
            {
                ScreenshotResult shot;
                bool busy = false;
                try
                {
                    if (ScreenshotCapturesPlayback)
                    {
                        SetBusy(busy = true);
                        var session = _media.PlaybackSession;
                        resume = _wantsPlayback || session.PlaybackState == MediaPlaybackState.Playing;
                        if (resume) { _wantsPlayback = _resumeAfterOpen = false; _media.Pause(); ResetPlaybackBuffering(); }
                        var position = session.Position;
                        // Freeze the danmaku exactly at the paused position.
                        Danmaku.Update(position, false, 1);
                        SetStatus("正在截图…");
                        shot = await CapturePlaybackScreenshotAsync(_playback, position);
                    }
                    else
                    {
                        // The page is captured as it is: no busy ring or
                        // status text until the picture has been taken.
                        var image = await RenderPageAsync();
                        SetBusy(busy = true);
                        SetStatus("正在截图…");
                        shot = await EncodePageScreenshotAsync(image);
                    }
                    shot.FileName = ScreenshotStore.NewFileName(DateTimeOffset.Now);
                    string title = ScreenshotCapturesPlayback ? VideoTitle.Text : null;
                    shot.File = await ScreenshotStore.SaveAsync(shot.Png, shot.FileName, title);
                }
                finally { if (busy) SetBusy(false); }
                if (_disposed) return;
                SetStatus("截图已保存到 个人中心 > 已保存的截图");
                bool keep = await ShowScreenshotDialogAsync(shot);
                if (!keep)
                {
                    try { await shot.File.DeleteAsync(Windows.Storage.StorageDeleteOption.PermanentDelete); } catch (Exception) { }
                    SetStatus("已放弃这张截图，按 View 键重新截图");
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("screenshot-failed error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8"));
                if (!_disposed) SetStatus("截图失败：" + Friendly(ex));
            }
            finally
            {
                _capturingScreenshot = false;
                if (resume && !_disposed && _watching && _media.Source != null)
                {
                    _wantsPlayback = _resumeAfterOpen = true;
                    if (_inBackground) _media.Play(); else await PlayWithDisplayAsync();
                }
            }
        }

        // ---- Capture ------------------------------------------------------

        private double PageScreenshotScale()
        {
            double width = Math.Max(1, Root.ActualWidth), height = Math.Max(1, Root.ActualHeight);
            return Math.Min(ScreenshotMaximumWidth / width, ScreenshotMaximumHeight / height);
        }

        // The footer status line (e.g. the previous 截图已保存) is left out of the picture.
        private async Task<RenderedElement> RenderPageAsync()
        {
            double opacity = StatusText.Opacity;
            StatusText.Opacity = 0;
            try { return await RenderElementAsync(Root, PageScreenshotScale()); }
            finally { StatusText.Opacity = opacity; }
        }

        private async Task<ScreenshotResult> EncodePageScreenshotAsync(RenderedElement image)
        {
            var device = CanvasDevice.GetSharedDevice();
            using (var bitmap = CanvasBitmap.CreateFromBytes(device, image.Pixels, image.Width, image.Height,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied))
            using (var target = new CanvasRenderTarget(device, image.Width, image.Height, 96))
            {
                using (var session = target.CreateDrawingSession())
                {
                    session.Clear(Color.FromArgb(255, 0x0D, 0x0D, 0x10));
                    session.DrawImage(bitmap);
                }
                return new ScreenshotResult { Png = await EncodePngAsync(target), Width = image.Width, Height = image.Height };
            }
        }

        private async Task<ScreenshotResult> CapturePlaybackScreenshotAsync(PlaybackInfo playback, TimeSpan position)
        {
            // Everything that lives on screen is read now, before any await.
            double playerWidth = Math.Max(1, Player.ActualWidth), playerHeight = Math.Max(1, Player.ActualHeight);
            bool danmakuShown = Danmaku.Visibility == Visibility.Visible && DanmakuMaskHost.Visibility == Visibility.Visible
                && DanmakuMaskHost.Opacity > 0 && Danmaku.ActualWidth > 0;
            var danmaku = danmakuShown ? Danmaku.Snapshot() : (IReadOnlyList<DanmakuSnapshotItem>)Array.Empty<DanmakuSnapshotItem>();
            var danmakuSettings = Danmaku.Settings;
            var danmakuOrigin = danmakuShown ? Danmaku.TransformToVisual(Player).TransformPoint(new Point(0, 0)) : new Point();
            bool subtitleShown = SubtitleLayer.Visibility == Visibility.Visible && SubtitleLayer.ActualWidth > 0 && !string.IsNullOrWhiteSpace(SubtitleText.Text);
            var subtitleOrigin = subtitleShown ? SubtitleLayer.TransformToVisual(Player).TransformPoint(new Point(0, 0)) : new Point();

            // The output covers the player area (letterbox included, as seen on
            // screen) at the video's own pixel density, 3840 x 2160 at most.
            int sourceWidth = playback.VideoWidth > 0 ? playback.VideoWidth : 1920;
            int sourceHeight = playback.VideoHeight > 0 ? playback.VideoHeight : 1080;
            double scale = ScreenshotScale(playerWidth, playerHeight, sourceWidth, sourceHeight);
            RenderedElement subtitle = null;
            if (subtitleShown)
            {
                try { subtitle = await RenderElementAsync(SubtitleLayer, scale); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { PlaybackDiagnosticsLog.Record("screenshot-subtitle-failed hresult=" + ex.HResult.ToString("X8")); }
            }

            var clock = Stopwatch.StartNew();
            GrabbedFrame frame = null;
            string notice = "";
            if (playback.IsDolbyVision && !playback.DolbyVisionBaseLayer && playback.DolbyVisionProfile8Output == 0)
                notice = "杜比视界 Profile 5 视频暂不能截取画面，只保存了弹幕和字幕。";
            else
            {
                try { frame = await GrabVideoFrameAsync(playback, position); }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                { PlaybackDiagnosticsLog.Record("screenshot-frame-failed error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8")); }
                if (frame == null) notice = "未能截取视频画面，只保存了弹幕和字幕。";
            }
            var transfer = ScreenshotTransferOf(playback);
            if (frame != null) await Task.Run(() => ScreenshotToneMapper.Apply(frame.Bgra, transfer));
            if (AppVersionInfo.IsTestBuild)
                PlaybackDiagnosticsLog.Record("screenshot-frame position=" + position.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)
                    + " size=" + (frame == null ? "-" : frame.Width + "x" + frame.Height + " display=" + frame.DisplayWidth)
                    + " exact=" + (frame?.Exact ?? false) + " transfer=" + transfer + " ms=" + clock.ElapsedMilliseconds
                    + " danmaku=" + danmaku.Count + " subtitle=" + (subtitle != null));

            if (frame != null) scale = ScreenshotScale(playerWidth, playerHeight, frame.DisplayWidth, frame.Height);
            int outputWidth = Math.Max(1, (int)Math.Round(playerWidth * scale)), outputHeight = Math.Max(1, (int)Math.Round(playerHeight * scale));
            var device = CanvasDevice.GetSharedDevice();
            using (var target = new CanvasRenderTarget(device, outputWidth, outputHeight, 96))
            {
                using (var session = target.CreateDrawingSession())
                {
                    session.Clear(Colors.Black);
                    if (frame != null)
                    {
                        using (var video = CanvasBitmap.CreateFromBytes(device, frame.Bgra, frame.Width, frame.Height,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Ignore))
                        {
                            double fit = Math.Min(playerWidth / frame.DisplayWidth, playerHeight / frame.Height);
                            double width = frame.DisplayWidth * fit * scale, height = frame.Height * fit * scale;
                            var destination = new Rect((outputWidth - width) / 2, (outputHeight - height) / 2, width, height);
                            session.DrawImage(video, destination, new Rect(0, 0, frame.Width, frame.Height), 1, CanvasImageInterpolation.HighQualityCubic);
                        }
                    }
                    DrawDanmaku(session, danmaku, danmakuSettings, danmakuOrigin, scale);
                    if (subtitle != null)
                    {
                        using (var bitmap = CanvasBitmap.CreateFromBytes(device, subtitle.Pixels, subtitle.Width, subtitle.Height,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied))
                            session.DrawImage(bitmap, new Rect(subtitleOrigin.X * scale, subtitleOrigin.Y * scale,
                                SubtitleLayer.ActualWidth * scale, SubtitleLayer.ActualHeight * scale));
                    }
                }
                return new ScreenshotResult { Png = await EncodePngAsync(target), Width = outputWidth, Height = outputHeight, Notice = notice };
            }
        }

        private static double ScreenshotScale(double playerWidth, double playerHeight, int videoWidth, int videoHeight)
        {
            double fit = Math.Min(playerWidth / Math.Max(1, videoWidth), playerHeight / Math.Max(1, videoHeight));
            // Video pixels per player unit; at least 1080p so danmaku text stays sharp.
            double scale = 1 / fit;
            scale = Math.Max(scale, Math.Min(1920 / playerWidth, 1080 / playerHeight));
            return Math.Min(scale, Math.Min(ScreenshotMaximumWidth / playerWidth, ScreenshotMaximumHeight / playerHeight));
        }

        private static ScreenshotTransfer ScreenshotTransferOf(PlaybackInfo playback)
        {
            if (playback.DolbyVisionHlgFfmpeg || playback.DolbyVisionHlgAsSdr || playback.DolbyVisionHlgTransferPatch) return ScreenshotTransfer.Hlg;
            return playback.IsHdr10 ? ScreenshotTransfer.Pq : ScreenshotTransfer.Sdr;
        }

        private static void DrawDanmaku(CanvasDrawingSession session, IReadOnlyList<DanmakuSnapshotItem> items, DanmakuSettings settings, Point origin, double scale)
        {
            if (items.Count == 0) return;
            float s = (float)scale;
            byte alpha = (byte)Math.Round(255 * Math.Max(0, Math.Min(1, settings.Opacity)));
            var edge = Color.FromArgb(alpha, 0, 0, 0);
            foreach (var item in items)
            {
                using (var format = new CanvasTextFormat
                {
                    FontFamily = "Segoe UI", FontWeight = FontWeights.SemiBold, FontSize = (float)Math.Max(1, item.FontSize * scale),
                    WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character
                })
                using (var layout = new CanvasTextLayout(session, item.Text, format, (float)Math.Max(1, item.MaxWidth * scale), 0))
                {
                    float x = (float)((origin.X + item.X) * scale), y = (float)((origin.Y + item.Y) * scale);
                    var color = Color.FromArgb(alpha, (byte)(item.Rgb >> 16), (byte)(item.Rgb >> 8), (byte)item.Rgb);
                    switch (settings.StrokeStyle)
                    {
                        case DanmakuStrokeStyle.Shadow:
                            session.DrawTextLayout(layout, x + 2 * s, y + 2 * s, Color.FromArgb((byte)(alpha * 0.9), 0, 0, 0));
                            break;
                        case DanmakuStrokeStyle.Outline:
                        case DanmakuStrokeStyle.Heavy:
                            using (var geometry = CanvasGeometry.CreateText(layout))
                            using (var stroke = new CanvasStrokeStyle { LineJoin = CanvasLineJoin.Round })
                                session.DrawGeometry(geometry, x, y, edge, (settings.StrokeStyle == DanmakuStrokeStyle.Heavy ? 4f : 2.2f) * s, stroke);
                            break;
                    }
                    session.DrawTextLayout(layout, x, y, color);
                }
            }
        }

        // ---- Video frame --------------------------------------------------

        // Decodes the frame at the given position from its own copy of the
        // source (an exact seek first; if that is too slow, the nearest
        // preceding keyframe). The player keeps its stream untouched.
        private async Task<GrabbedFrame> GrabVideoFrameAsync(PlaybackInfo playback, TimeSpan position)
        {
            var exact = await TryGrabAsync(playback, position, true, ScreenshotExactFrameBudget);
            if (exact != null) return exact;
            return await TryGrabAsync(playback, position, false, ScreenshotKeyframeBudget);
        }

        private async Task<GrabbedFrame> TryGrabAsync(PlaybackInfo playback, TimeSpan position, bool exactSeek, TimeSpan budget)
        {
            var cts = new CancellationTokenSource(budget);
            IRandomAccessStream stream = null;
            FrameGrabber grabber = null;
            Task<VideoFrame> extract = null;
            try
            {
                stream = await OpenScreenshotSourceAsync(playback, cts.Token);
                grabber = await FrameGrabber.CreateFromStreamAsync(stream).AsTask(cts.Token);
                extract = grabber.ExtractVideoFrameAsync(position, exactSeek).AsTask();
                var finished = await Task.WhenAny(extract, Task.Delay(Timeout.Infinite, cts.Token));
                if (finished != extract)
                {
                    PlaybackDiagnosticsLog.Record("screenshot-grab-timeout exact=" + exactSeek);
                    return null;
                }
                var frame = await extract;
                if (frame == null) return null;
                using (frame)
                {
                    int width = (int)frame.PixelWidth, height = (int)frame.PixelHeight;
                    var bytes = frame.PixelData.ToArray();
                    if (width <= 0 || height <= 0 || bytes.Length < width * height * 4) return null;
                    double aspect = frame.DisplayAspectRatio;
                    int displayWidth = aspect > 0.1 && aspect < 10 ? Math.Max(1, (int)Math.Round(height * aspect)) : width;
                    return new GrabbedFrame { Bgra = bytes, Width = width, Height = height, DisplayWidth = displayWidth, Exact = exactSeek };
                }
            }
            catch (OperationCanceledException)
            {
                PlaybackDiagnosticsLog.Record("screenshot-grab-timeout exact=" + exactSeek + " stage=open");
                return null;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("screenshot-grab-failed exact=" + exactSeek + " error=" + ex.GetType().Name + " hresult=" + ex.HResult.ToString("X8"));
                return null;
            }
            finally
            {
                // A decode that outlived its budget releases its source when it ends.
                if (extract != null && !extract.IsCompleted)
                {
                    var lateGrabber = grabber; var lateStream = stream;
                    _ = extract.ContinueWith(task => { _ = task.Exception; lateGrabber?.Dispose(); lateStream?.Dispose(); }, TaskScheduler.Default);
                }
                else { grabber?.Dispose(); stream?.Dispose(); }
                cts.Dispose();
            }
        }

        private async Task<IRandomAccessStream> OpenScreenshotSourceAsync(PlaybackInfo playback, CancellationToken token)
        {
            if (!string.IsNullOrEmpty(playback.OfflineEntryId))
            {
                var entry = OfflineCache.Instance.Entries.FirstOrDefault(item => item.Id == playback.OfflineEntryId);
                if (entry == null) throw new InvalidOperationException("离线缓存已被删除。");
                var folder = await OfflineCache.EntryFolderAsync(entry);
                var file = await folder.GetFileAsync("video.mp4");
                return await file.OpenReadAsync();
            }
            var urls = playback.DashVideoUrls.Count > 0 ? playback.DashVideoUrls
                : new[] { playback.Url }.Concat(playback.BackupUrls).Where(url => !string.IsNullOrEmpty(url)).ToArray();
            if (urls.Count == 0) throw new InvalidOperationException("没有可用的视频地址。");
            return await OpenSplitStreamAsync(urls, new DownloadSpeedMeter(), token);
        }

        // ---- Helpers ------------------------------------------------------

        private sealed class RenderedElement
        {
            internal byte[] Pixels;
            internal int Width, Height;
        }

        private static async Task<RenderedElement> RenderElementAsync(UIElement element, double scale)
        {
            var size = element.RenderSize;
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(element, Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
            var pixels = await bitmap.GetPixelsAsync();
            return new RenderedElement { Pixels = pixels.ToArray(), Width = bitmap.PixelWidth, Height = bitmap.PixelHeight };
        }

        private static async Task<byte[]> EncodePngAsync(CanvasRenderTarget target)
        {
            using (var memory = new InMemoryRandomAccessStream())
            {
                await target.SaveAsync(memory, CanvasBitmapFileFormat.Png);
                var bytes = new byte[memory.Size];
                memory.Seek(0);
                await memory.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
                return bytes;
            }
        }

        // ---- Dialog -------------------------------------------------------

        // Returns false when the user chose 重新截图 (discard this one).
        private async Task<bool> ShowScreenshotDialogAsync(ScreenshotResult shot)
        {
            var light = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF7));
            var grey = new SolidColorBrush(Color.FromArgb(255, 0x9A, 0x9A, 0xA2));
            var preview = new BitmapImage { DecodePixelWidth = 1280 };
            using (var memory = new InMemoryRandomAccessStream())
            {
                await memory.WriteAsync(shot.Png.AsBuffer());
                memory.Seek(0);
                await preview.SetSourceAsync(memory);
            }

            // The dialog is laid out in window units (960 x 540 on Xbox), not
            // in the page's 1280 x 720 Viewbox. The QR row has a fixed height
            // and the preview takes what is left, so the row is never pushed
            // out of the dialog's scroll area.
            const double rowHeight = 96, spacing = 12;
            var bounds = Window.Current.Bounds;
            double aspect = shot.Width / (double)Math.Max(1, shot.Height);
            double previewHeight = Math.Max(120, Math.Min(360, bounds.Height - 240 - rowHeight - spacing));
            double bodyWidth = Math.Max(460, Math.Min(Math.Min(640, bounds.Width - 200), previewHeight * aspect));
            previewHeight = Math.Min(previewHeight, bodyWidth / aspect);
            var body = new StackPanel { Spacing = spacing, Width = bodyWidth };
            body.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10), Height = previewHeight, Width = Math.Min(bodyWidth, previewHeight * aspect),
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new ImageBrush { ImageSource = preview, Stretch = Stretch.Uniform }
            });
            var qrImage = new Image { Stretch = Stretch.Uniform };
            var qrBox = new Border
            {
                Width = rowHeight, Height = rowHeight, CornerRadius = new CornerRadius(8), Padding = new Thickness(5),
                Background = new SolidColorBrush(Colors.White), Child = qrImage
            };
            // Retail Xbox blocks inbound LAN connections to UWP apps, so the
            // QR download only exists in developer-mode test builds.
            bool lanShare = LanFeaturesAvailable;
            if (!lanShare) qrBox.Visibility = Visibility.Collapsed;
            var title = new TextBlock { Text = lanShare ? "手机扫码下载" : "已保存到 个人中心 > 已保存的截图", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = light, TextWrapping = TextWrapping.Wrap };
            var lan = new TextBlock { Text = lanShare ? "请将手机与 Xbox 连接至同一局域网 · 也已保存到 个人中心 > 已保存的截图" : "最多保留最近 " + ScreenshotStore.MaximumKept + " 张，可在那里查看和删除",
                FontSize = 12, Foreground = grey, TextWrapping = TextWrapping.Wrap };
            var size = new TextBlock { Text = shot.Width + " × " + shot.Height + " · PNG", FontSize = 12, Foreground = grey };
            var texts = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(title); texts.Children.Add(lan); texts.Children.Add(size);
            if (shot.Notice.Length > 0) texts.Children.Add(new TextBlock { Text = shot.Notice, FontSize = 12, Foreground = grey, TextWrapping = TextWrapping.Wrap, MaxLines = 2 });
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(qrBox);
            Grid.SetColumn(texts, 1); row.Children.Add(texts);
            body.Children.Add(row);

            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            heading.Children.Add(new FontIcon { Glyph = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x5B, 0xD0, 0x8B)), VerticalAlignment = VerticalAlignment.Center });
            heading.Children.Add(new TextBlock { Text = "截图成功", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = light, VerticalAlignment = VerticalAlignment.Center });

            var dialog = new ContentDialog
            {
                Title = heading, Content = body, PrimaryButtonText = "重新截图", CloseButtonText = "完成",
                DefaultButton = ContentDialogButton.None, RequestedTheme = ElementTheme.Dark, RequiresPointer = RequiresPointer.Never,
                Background = new SolidColorBrush(Color.FromArgb(255, 0x18, 0x18, 0x1B)),
                PrimaryButtonStyle = ScreenshotButtonStyle(Color.FromArgb(255, 0x33, 0x33, 0x36), Colors.White),
                CloseButtonStyle = ScreenshotButtonStyle(Color.FromArgb(255, 0xED, 0xED, 0xED), Color.FromArgb(255, 0x11, 0x11, 0x14))
            };
            dialog.Resources["ContentDialogMaxWidth"] = 780d;
            dialog.CornerRadius = new CornerRadius(14);
            bool keep = true;
            dialog.PrimaryButtonClick += (s, e) => keep = false;
            ScreenshotShareServer server = null;
            bool closed = false;
            dialog.Closed += (s, e) => { closed = true; _lastBack = DateTimeOffset.UtcNow; server?.Dispose(); };
            dialog.Opened += async (s, e) =>
            {
                // No DefaultButton (it would repaint 完成 in the accent colour);
                // 完成 is focused here instead.
                var close = FindDescendant<Button>(dialog, "CloseButton");
                close?.Focus(FocusState.Keyboard);
                if (!lanShare) return;
                var started = await ScreenshotShareServer.StartAsync(shot.Png, shot.FileName);
                // The server lives only while the dialog is open.
                if (closed) { started?.Dispose(); return; }
                server = started;
                if (server == null)
                {
                    qrBox.Visibility = Visibility.Collapsed;
                    title.Text = "已保存到 个人中心 > 已保存的截图";
                    lan.Text = "未能开启局域网下载，请确认 Xbox 已连接到局域网。";
                    return;
                }
                try { qrImage.Source = await RenderQrAsync(server.Url); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { PlaybackDiagnosticsLog.Record("screenshot-qr-failed hresult=" + ex.HResult.ToString("X8")); }
            };
            _dialogOpen = true; _activeGeneralDialog = dialog; DisablePointerCursor();
            try { await dialog.ShowAsync(); }
            finally
            {
                server?.Dispose();
                _activeGeneralDialog = null; _dialogOpen = false;
                if (!_disposed) { if (_watching && !_creatorVisible && !_libraryVisible) ShowControls(); RestoreNavigationFocus(); }
            }
            return keep;
        }

        private static T FindDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; ++index)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is T match && match.Name == name) return match;
                var found = FindDescendant<T>(child, name);
                if (found != null) return found;
            }
            return null;
        }

        private static Style ScreenshotButtonStyle(Color background, Color foreground)
        {
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(background)));
            style.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(foreground)));
            style.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 36d));
            style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
            style.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
            return style;
        }
    }
}
