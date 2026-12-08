using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.UI.Xaml;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        // Paid PGC episodes (is_preview) play their free preview. When it
        // ends, the player shows the price, the account's B-coin balance and a
        // QR code for the episode's official page; buying happens in the
        // official client and 重试播放 continues from the preview's end.
        private bool _playbackIsPreview;
        private TimeSpan? _paywallPosition;
        private bool _paywallRetry;
        private int _paywallGeneration;

        private bool PaywallVisible => _paywallPosition.HasValue && ErrorPanel.Visibility == Visibility.Visible;

        private void HidePreviewPaywall()
        {
            ++_paywallGeneration;
            _paywallPosition = null;
            PaywallDetails.Visibility = Visibility.Collapsed;
            PaywallQr.Source = null;
            PaywallBalance.Text = "";
        }

        private async Task ShowPreviewPaywallAsync(TimeSpan position, string notice = "")
        {
            var episode = _playingEpisodeItem;
            if (episode == null || episode.EpisodeId <= 0) return;
            int generation = ++_paywallGeneration;
            var watch = _watchCts;
            var token = watch?.Token ?? CancellationToken.None;
            _wantsPlayback = _resumeAfterOpen = false;
            _paywallPosition = position;
            PlaybackError.Text = (notice.Length > 0 ? notice + "\n" : "") + "试看结束，请支付以继续观看";
            PaywallBalance.Text = _api.IsLoggedIn ? "正在读取 B 币余额…" : "登录后可查看 B 币余额";
            PaywallDetails.Visibility = Visibility.Visible;
            ErrorPanel.Visibility = Visibility.Visible;
            OfficialVideoButton.Visibility = Visibility.Visible;
            UpdatePlaybackUi(); ShowControls();
            SetStatus("试看结束 · 购买后按「重试播放」继续观看");
            string url = "https://www.bilibili.com/bangumi/play/ep" + episode.EpisodeId.ToString(CultureInfo.InvariantCulture);
            try
            {
                var qr = await RenderQrAsync(url);
                if (generation == _paywallGeneration && !_disposed) PaywallQr.Source = qr;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { PlaybackDiagnosticsLog.Record("paywall-qr-failed hresult=" + ex.HResult.ToString("X8")); }

            var season = _playingSeason != null && _playingSeason.Episodes.Any(item => item.EpisodeId == episode.EpisodeId) ? _playingSeason : null;
            var seasonTask = season != null && season.PaymentPrice.Length > 0 ? Task.FromResult(season) : ReadPaywallSeasonAsync(episode, token);
            var statsTask = ReadPaywallStatsAsync(token);
            season = await seasonTask ?? season;
            var stats = await statsTask;
            if (generation != _paywallGeneration || _disposed || watch != _watchCts || episode != _playingEpisodeItem) return;
            // Premium members pay payment.vip_price (e.g. 2.4 instead of 3.0).
            string price = _api.CurrentUser?.IsPremium == true && season?.PaymentVipPrice.Length > 0 ? season.PaymentVipPrice : season?.PaymentPrice ?? "";
            bool bcoins = season?.PaymentAllowsBCoins ?? true;
            PlaybackError.Text = (notice.Length > 0 ? notice + "\n" : "")
                + (price.Length > 0 ? "试看结束，请支付 " + price + (bcoins ? " B币" : " 元") + " 以继续观看" : "试看结束，请在 B 站购买后继续观看");
            PaywallBalance.Text = stats != null && stats.BCoins >= 0
                ? "当前 B 币余额：" + stats.BCoins.ToString("0.##", CultureInfo.InvariantCulture)
                : _api.IsLoggedIn ? "B 币余额暂时无法读取" : "登录后可查看 B 币余额";
            if (AppVersionInfo.IsTestBuild)
                PlaybackDiagnosticsLog.Record("paywall ep=" + episode.EpisodeId + " position=" + position.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)
                    + " price=" + price + " bcoins=" + bcoins + " balance=" + (stats?.BCoins ?? -1).ToString("0.##", CultureInfo.InvariantCulture));
        }

        private async Task<AccountSeasonDetail> ReadPaywallSeasonAsync(AccountLibraryItem episode, CancellationToken token)
        {
            try { return await _api.GetPublicSeasonDetailAsync(episode.SeasonId, episode.EpisodeId, token); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        private async Task<AccountStats> ReadPaywallStatsAsync(CancellationToken token)
        {
            if (!_api.IsLoggedIn) return null;
            try { return await _api.GetAccountStatsAsync(token); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        // 重试播放 on the paywall: reload from where the preview ended. If the
        // platform still returns only the preview, the paywall stays.
        private async Task RetryAfterPaywallAsync()
        {
            var position = _paywallPosition ?? TimeSpan.Zero;
            _paywallRetry = true;
            _restorePosition = position;
            _resumeAfterOpen = _wantsPlayback = true;
            await LoadPartAsync(_currentCid, null, true);
        }
    }
}
