using System;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Services;

namespace BiliXbox.Controls
{
    public sealed partial class LiveHubView
    {
        // The account's cloud history now contains the room being watched.
        public event Action WatchedRoomReported;

        // Open a room without loading the room list first (播放历史).
        public Task OpenRoomDirectAsync(long roomId, CancellationToken token)
        {
            _external = token;
            Cancel(ref _browseCts);
            _browseBusy = false;
            _browseCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            return OpenRoomAsync(roomId);
        }

        // Best effort: a refused report never affects playback.
        private async void ReportWatchedRoom(long roomId, CancellationToken token)
        {
            if (CurrentMid <= 0) return;
            try
            {
                await _api.ReportLiveHistoryAsync(roomId, token);
                PlaybackDiagnosticsLog.Record("live-history-reported room=" + roomId);
                WatchedRoomReported?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { PlaybackDiagnosticsLog.Record("live-history-failed room=" + roomId + " " + ex.GetType().Name + ": " + ex.Message); }
        }
    }
}
