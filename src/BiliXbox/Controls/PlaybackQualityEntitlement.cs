using BiliXbox.Models;

namespace BiliXbox.Controls
{
    // Entitlement hints are independent of codec/display availability: a
    // hardware failure must not hide the user's missing login or membership.
    internal static class PlaybackQualityEntitlement
    {
        internal static string Badge(PlaybackQuality quality, bool loggedIn, bool premium)
        {
            bool needsPremium = quality.RequiresPremium;
            if (!loggedIn && (quality.RequiresLogin || needsPremium)) return "需要登录";
            return loggedIn && !premium && needsPremium ? "需要大会员" : "";
        }
    }
}
