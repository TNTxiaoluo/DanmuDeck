using System;
using System.Threading.Tasks;
using Windows.Media.Playback;

namespace BiliXbox.Controls
{
    // Phone casting (MainPage.Cast) drives the live room through these.
    public sealed partial class LiveHubView
    {
        public bool IsBrowseBusy => _browseBusy;

        public Task OpenRoomFromCastAsync(long roomId) => OpenRoomAsync(roomId);

        public void LeaveRoomFromCast() { if (IsPlayingRoom) LeaveRoom(); }

        public void SetPlayingFromCast(bool play)
        {
            if (_player == null) return;
            bool playing = false;
            try { playing = _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing; } catch (Exception) { }
            if (playing != play) TogglePlayback();
        }

        public void SetDanmakuFromCast(bool open) { if (_danmaku != open) ToggleDanmaku(); }

        // playState for the phone: 4 playing, 5 paused, 3 loading, 0 no room.
        // Called from the cast timer thread; MediaPlayer is agile.
        public int CastPlayState()
        {
            var player = _player;
            if (_room == null) return 0;
            if (player == null) return 3;
            try
            {
                var state = player.PlaybackSession.PlaybackState;
                return state == MediaPlaybackState.Playing ? 4 : state == MediaPlaybackState.Paused || state == MediaPlaybackState.None ? 5 : 3;
            }
            catch (Exception) { return 0; }
        }
    }
}
