using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        private PlaybackDisplayController _playbackDisplay;
        private CancellationTokenSource _displayPlayCts;
        private Task _displayPlayTask;
        private object _displayPlaySource;
        private CancellationTokenSource _displayPlayWatch;
        private int _displayPlayGeneration;
        private volatile bool _displaySuspended;

        // The page calls these methods on its UI dispatcher. Constructing a
        // controller is lazy and never queries the HDMI factory during startup.
        private PlaybackDisplayController PlaybackDisplay
            => _playbackDisplay ?? (_playbackDisplay = new PlaybackDisplayController());

        private async Task<PlaybackInfo> PrepareSourceDisplayAsync(PlaybackInfo playback, CancellationToken token)
        {
            var visited = new HashSet<PlaybackInfo>();
            string failure = "";
            while (playback != null && visited.Count < 16 && visited.Add(playback))
            {
                token.ThrowIfCancellationRequested();
                if (_displaySuspended) throw new OperationCanceledException(token);
                RecordPlaybackTrack("display-prepare-start", playback);
                if (await PlaybackDisplay.PrepareAsync(playback, token))
                {
                    token.ThrowIfCancellationRequested();
                    if (_displaySuspended) throw new OperationCanceledException(token);
                    RecordPlaybackTrack("display-prepare-ready", playback, " " + PlaybackDisplay.Diagnostic);
                    if (failure.Length > 0) playback.QualityNotice = failure + "改用实际 " + playback.Quality
                        + (playback.UsesSdrToneMapping ? " SDR（HDR10 源，系统色调映射）" : playback.IsHdr10 ? " HDR10" : " SDR") + " 播放源。";
                    return playback;
                }
                token.ThrowIfCancellationRequested();
                failure = string.IsNullOrWhiteSpace(PlaybackDisplay.FailureReason) ? "当前轨道的显示模式无法启用。" : PlaybackDisplay.FailureReason;
                playback.QualityFailure = PlaybackQualityFailure.DisplayFailed;
                RecordPlaybackTrack("display-prepare-failed", playback);
                playback = playback.CodecFallback;
            }
            throw new InvalidOperationException("当前显示器无法启用此画质的输出模式，请选择较低画质或 SDR 视频。");
        }

        private void CancelDisplayPlayRequest() => Cancel(ref _displayPlayCts);

        private async Task ResetPlaybackDisplayAsync(bool force = false)
        {
            CancelDisplayPlayRequest();
            var display = _playbackDisplay;
            if (display == null) return;
            try { await display.ResetAsync(force); }
            catch (Exception) { /* Playback is already paused; a later prepare retries the output mode. */ }
            if (!_disposed && _watching && !_inBackground) UpdateQualities();
        }

        private Task PlayWithDisplayAsync()
        {
            // MediaOpened, SMTC and the refill policy can request play together.
            // Share the in-flight preparation instead of cancelling an OS HDMI
            // request which cannot itself be cancelled (and forces a reset).
            if (_displayPlayTask != null && !_displayPlayTask.IsCompleted
                && _displayPlayCts != null && !_displayPlayCts.IsCancellationRequested
                && ReferenceEquals(_displayPlaySource, _media.Source)
                && _displayPlayGeneration == _partGeneration && _displayPlayWatch == _watchCts)
                return _displayPlayTask;
            _displayPlaySource = _media.Source;
            _displayPlayGeneration = _partGeneration;
            _displayPlayWatch = _watchCts;
            return _displayPlayTask = PlayWithDisplayCoreAsync();
        }

        private async Task PlayWithDisplayCoreAsync()
        {
            if (_inBackground && _backgroundAudio && _wantsPlayback && _watching && _media.Source != null) { _media.Play(); return; }
            if (_disposed || !_watching || _displaySuspended || !_wantsPlayback || _libraryVisible || _creatorVisible
                || _media.Source == null || _playback == null || _watchCts == null) return;
            CancelDisplayPlayRequest();
            var source = _media.Source;
            var playback = _playback;
            var watch = _watchCts;
            if (_partCts == null) _partCts = CancellationTokenSource.CreateLinkedTokenSource(watch.Token);
            int generation = _partGeneration;
            var owner = _displayPlayCts = CancellationTokenSource.CreateLinkedTokenSource(watch.Token);
            var token = owner.Token;
            try
            {
                bool prepared = await PlaybackDisplay.PrepareAsync(playback, token);
                token.ThrowIfCancellationRequested();
                if (_displayPlayCts != owner || _disposed || !_watching || _displaySuspended || !_wantsPlayback
                    || _creatorVisible || _libraryVisible || generation != _partGeneration || _watchCts != watch
                    || _media.Source != source || _playback != playback) return;
                if (!prepared)
                {
                    var fallback = playback.CodecFallback;
                    if (fallback != null && _video != null)
                    {
                        playback.CodecFallback = null;
                        fallback.QualityNotice = (string.IsNullOrWhiteSpace(PlaybackDisplay.FailureReason) ? "当前显示模式无法恢复。" : PlaybackDisplay.FailureReason)
                            + "改用实际 " + fallback.Quality + (fallback.UsesSdrToneMapping ? " SDR（HDR10 源，系统色调映射）" : fallback.IsHdr10 ? " HDR10" : " SDR") + " 播放源。";
                        await LoadPartAsync(_currentCid, fallback.QualityId, true, fallback);
                        return;
                    }
                    throw new InvalidOperationException("当前显示器无法恢复此画质的输出模式，请选择其他画质。");
                }
                _media.Play();
                UpdateQualities();
                UpdatePlaybackUi();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || _displaySuspended) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && generation == _partGeneration && _media.Source == source
                    && _playback == playback && !_disposed)
                {
                    _wantsPlayback = _resumeAfterOpen = false;
                    _media.Pause();
                    SetStatus("显示模式设置失败：" + Friendly(ex));
                    await ResetPlaybackDisplayAsync();
                    if (!_disposed && generation == _partGeneration && _media.Source == source) UpdatePlaybackUi();
                }
            }
            finally { if (_displayPlayCts == owner) Cancel(ref _displayPlayCts); }
        }

        // Resuming does not autoplay. The next explicit play reapplies the
        // mode for the still-current source after the suspension reset.
        public void ResumeDisplayPlayback() { _displaySuspended = false; }

        public async Task SuspendPlaybackAsync()
        {
            var historyFlush = FlushPlaybackHistoryAsync();
            if (_backgroundAudio && _inBackground && _watching) { SuspendGamepadInput(); await historyFlush; return; }
            _displaySuspended = true;
            ++_partGeneration;
            Cancel(ref _partCts);
            SuspendPlayback();
            await historyFlush;
            await ResetPlaybackDisplayAsync();
        }

        private static void MergePlaybackQualities(PlaybackInfo current, PlaybackInfo latest)
        {
            current.CapabilityDiagnostic = latest.CapabilityDiagnostic;
            current.AvailableAudioModes = latest.AvailableAudioModes;
            current.AvailableVideoCodecs = latest.AvailableVideoCodecs;
            var qualities = latest.AvailableQualities.ToList();
            var playing = qualities.FirstOrDefault(item => item.Id == current.QualityId);
            if (playing == null)
            {
                playing = new PlaybackQuality { Id = current.QualityId, Label = current.Quality };
                qualities.Add(playing);
            }
            // A narrow catalogue cannot invalidate the actual stream, but an
            // explicit device block must stay hidden after a display change.
            if (playing.IsVisible && !playing.IsCapabilityPending)
            {
                playing.HasPlaybackSource = playing.IsAvailable = true;
                playing.IsProbe = false;
                playing.Reason = "";
            }
            current.AvailableQualities = qualities.OrderByDescending(item => item.Id).ToList();
        }

    }
}
