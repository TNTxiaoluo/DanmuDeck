using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Core;
using Windows.UI.Xaml;

namespace BiliXbox
{
    // 播放历史 > 看过的直播: a room opened from the account library plays in
    // the live player, and leaving it returns to the history list.
    public sealed partial class MainPage
    {
        private bool _liveReturnsToLibrary;

        private async Task OpenLibraryLiveRoomAsync(long roomId)
        {
            AccountLibrary.StopRequests();
            _libraryVisible = false;
            AccountLibrary.Visibility = Visibility.Collapsed;
            _videoReturnsToCreator = _videoReturnsToLibrary = false;
            // Ends a video kept paused behind the library; its bookmark reopens it later.
            GoHome(false);
            ShowLiveSectionSurface();
            _liveReturnsToLibrary = true;
            Cancel(ref _liveCts);
            var owner = _liveCts = new CancellationTokenSource();
            try { await LiveHub.OpenRoomDirectAsync(roomId, owner.Token); }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        }

        // Any way of leaving the room (B, 离开, the phone) ends here. Deferred,
        // because switching rooms also reports a short "not playing" state.
        private async void QueueLiveReturnToLibrary()
        {
            if (!_liveReturnsToLibrary || LiveHub.IsPlayingRoom) return;
            try
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    if (_disposed || !_liveVisible || !_liveReturnsToLibrary || LiveHub.IsPlayingRoom || LiveHub.IsBrowseBusy) return;
                    ReturnToAccountLibraryFromVideo();
                });
            }
            catch (Exception) { /* The page may be unloading. */ }
        }
    }
}
