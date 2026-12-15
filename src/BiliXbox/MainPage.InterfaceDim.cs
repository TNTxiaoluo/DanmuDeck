using BiliXbox.Services;
using Windows.UI.Xaml;

namespace BiliXbox
{
    // Optional black layer over the light interface (设置 > 外观). It lies
    // above the whole page but is hidden whenever video is on screen: the
    // player, a live room and the phone-cast player.
    public sealed partial class MainPage
    {
        private int _dimSuppressed;

        private void InitializeInterfaceDim()
        {
            WatchView.RegisterPropertyChangedCallback(VisibilityProperty, (s, e) => UpdateInterfaceDim());
            LiveHub.RegisterPropertyChangedCallback(VisibilityProperty, (s, e) => UpdateInterfaceDim());
            LiveHub.PlaybackChanged += (s, e) => UpdateInterfaceDim();
            UpdateInterfaceDim();
        }

        private void SuppressInterfaceDim(bool suppress)
        {
            _dimSuppressed = System.Math.Max(0, _dimSuppressed + (suppress ? 1 : -1));
            UpdateInterfaceDim();
        }

        private void UpdateInterfaceDim(int? previewLevel = null)
        {
            int level = previewLevel ?? AppTheme.DimLevel;
            bool video = WatchView.Visibility == Visibility.Visible || _dimSuppressed > 0
                || LiveHub.Visibility == Visibility.Visible && LiveHub.IsPlayingRoom;
            bool show = AppTheme.IsLight && level > 0 && !video;
            InterfaceDimLayer.Opacity = AppTheme.DimOpacityFor(level);
            InterfaceDimLayer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
