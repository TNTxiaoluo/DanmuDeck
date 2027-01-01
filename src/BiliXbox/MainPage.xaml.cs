using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using QRCoder;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace BiliXbox
{
    public sealed partial class MainPage : Page
    {
        public ObservableCollection<VideoItem> Videos { get; } = new ObservableCollection<VideoItem>();
        public ObservableCollection<CommentItem> Comments { get; } = new ObservableCollection<CommentItem>();
        public ObservableCollection<CommentItem> Replies { get; } = new ObservableCollection<CommentItem>();

        private readonly BilibiliClient _api = new BilibiliClient();
        private readonly MediaPlayer _media = new MediaPlayer { AutoPlay = false };
        private readonly DispatcherTimer _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        private readonly InputPane _inputPane;
        private readonly PlayerUiState _playerUi = new PlayerUiState();
        private readonly PlayerInputState _playerInput = new PlayerInputState();
        private readonly PlaybackHealthState _playbackHealth = new PlaybackHealthState();
        private static readonly Thickness HomePadding = new Thickness(52, 28, 52, 12);
        private readonly FeedNavigationState _feedNavigation = new FeedNavigationState();
        private CancellationTokenSource _feedCts, _watchCts, _partCts;
        private CancellationTokenSource _replyCts;
        private CancellationTokenSource _qualityCts;
        private string _qualityRequestNotice = "";
        private CommentItem _replyRoot;
        private int _replyPage;
        private bool _viewingReplies, _loadingReplies, _replyHasMore;
        private long _loadedFeedAccountMid = -1;
        private bool _dispatchingPlayerAction;
        private HttpRandomAccessStream _stream;
        // HDR10 split transport: _stream carries the DASH video file as a plain
        // fragmented MP4 and this follower plays the separate audio file.
        private SplitAudioFollower _splitAudio;
        private MediaSource _source;
        private ContentDialog _activeLoginDialog, _activeGeneralDialog;
        private AdaptivePlaybackSource _adaptivePlayback;
        private DownloadSpeedMeter _activeDownloadSpeed;
        private VideoDetail _video;
        private string _requestedBvid, _requestedTitle;
        private int _commentPage, _partGeneration, _busyCount;
        private string _commentCursor = "";
        private readonly CommentPageGuard _commentPages = new CommentPageGuard();
        private CommentPage _lastCommentResult;
        private int _textInputRequest, _preferredQuality = 80, _qualityBeforeDolbyVision = 80;
        private const int DolbyVisionQuality = 126;
        private PlaybackInfo _playback;
        private TimeSpan? _restorePosition;
        private bool _resumeAfterOpen = true;
        private DateTimeOffset _lastBack = DateTimeOffset.MinValue;
        private long _currentCid;
        private bool _initialized, _watching, _updatingSlider, _seeking;
        private bool _loadingComments, _dialogOpen, _disposed, _hasNextFeed = true;
        private bool _commentsNeedRetry, _commentsLoadFailed, _refreshCommentsAfterLoad, _postingComment;
        private bool _inputPaneVisible, _sourceLoading, _sessionBuffering, _wantsPlayback;

        public MainPage()
        {
            AppTheme.ApplyAccent();
            InitializeComponent();
            PlaybackDiagnosticsLog.Enabled = AppVersionInfo.IsTestBuild || DiagnosticsSettings.UserLogging;
            if (AppVersionInfo.IsTestBuild) InitializePlaybackDiagnostics();
            if (AppVersionInfo.IsTestBuild) BilibiliClient.PlaybackCatalogueProbe = DolbyVisionProbe.Start;
            // Profile 8.1/8.4 as real Dolby Vision output; Store builds need it too,
            // or the TV stays in HDR10.
            BilibiliClient.DolbyVisionProfile8OutputEnabled = true;
            BilibiliClient.DrmDiagnosticsEnabled = AppVersionInfo.IsTestBuild;
            BilibiliClient.DrmMediaProbe = (data, token) => DrmMediaCheck.RunAsync(data, DrmMediaInspector.FetchHeadAsync, token);
            DanmakuOverlay.StrokeRenderer = new CompositionDanmakuStrokeRenderer();
            DanmakuOverlay.Motion = new DanmakuStoryboardMotion();
            DanmakuOverlay.SpriteFactory = CompositionDanmakuSprites.Create;
            InitializeDanmakuPerf();
            if (Windows.Storage.ApplicationData.Current.LocalSettings.Values.TryGetValue("preferredVideoQuality", out var saved)
                && saved is int savedQuality && savedQuality > 0)
                // Dolby Vision is a per-video choice; an older build may have
                // saved it as the default, which now means the HDR10 tier.
                _preferredQuality = savedQuality == DolbyVisionQuality ? 125 : savedQuality;
            _qualityBeforeDolbyVision = _preferredQuality;
            ReleaseVersionLabel.Text = AppVersionInfo.ApplicationLabel;
            _api.PlaybackDiagnostic += PlaybackDiagnosticsLog.Record;
            InitializeDanmakuSettings();
            InitializeCreatorHub();
            InitializeAccountLibrary();
            InitializeOfflineCache();
            InitializeAccountRelations();
            StartRemoteBridge();
            InitializeRemoteMedia();
            InitializePointerInput();
            InitializeDesktop();
            ApplyStaticHints();
            ControlHints.ModeChanged += ControlHints_ModeChanged;
            ApplySubtitleStyle();
            InitializeVideoInteractions();
            AppTheme.Apply(this);
            InitializeInterfaceDim();
            _preferredAudioMode = PlaybackPreferences.DefaultAudio;
            _preferredVideoCodec = PlaybackPreferences.PreferredVideoCodec;
            ApplyNavTabs();
            InitializeSections();
            InitializeViewingExperience();
            _inputPane = InputPane.GetForCurrentView();
            _inputPane.Showing += InputPane_Showing;
            _inputPane.Hiding += InputPane_Hiding;
            Player.SetMediaPlayer(_media);
            _media.AudioCategory = Windows.Media.Playback.MediaPlayerAudioCategory.Movie;
            Loaded += Page_Loaded;
            Unloaded += Page_Unloaded;
            _clock.Tick += Clock_Tick;
            _media.MediaOpened += Media_Opened;
            _media.MediaFailed += Media_Failed;
            _media.MediaEnded += Media_Ended;
            _media.PlaybackSession.PlaybackStateChanged += Playback_StateChanged;
            _media.PlaybackSession.NaturalVideoSizeChanged += Playback_NaturalVideoSizeChanged;
            _media.PlaybackSession.BufferingStarted += Playback_BufferingStarted;
            _media.PlaybackSession.BufferingEnded += Playback_BufferingEnded;
            RequiresPointer = RequiresPointer.Never;
            DisablePointerCursor();
            SeekSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(Seek_Pressed), true);
            SeekSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(Seek_Released), true);
            SeekSlider.PointerCaptureLost += Seek_Released;
            WatchView.PreviewKeyDown += Watch_PreviewKeyDown;
            WatchView.PreviewKeyUp += Watch_PreviewKeyUp;
            Root.PreviewKeyDown += Home_PreviewKeyDown;
            Root.PreviewKeyUp += Home_PreviewKeyUp;
            SystemNavigationManager.GetForCurrentView().BackRequested += Back_Requested;
            Window.Current.CoreWindow.KeyDown += Core_KeyDown;
            Window.Current.CoreWindow.KeyUp += Core_KeyUp;
            InitializeGamepadInput();
            InitializeScreenSaver();
        }

        private async void Page_Loaded(object sender, RoutedEventArgs e)
        {
            RecordUiDisplayDiagnostic();
            if (_initialized) return;
            _initialized = true;
            _clock.Start();
            StartGamepadInput();
            StartCastReceiver();
            StartRelayLink();
            // Attach tvOS-style composition focus lift to the main video grid.
            TvFocusEffects.AttachCardFocus(VideoGrid);
            TvFocusEffects.AttachCardFocus(UserGrid);
            TvFocusEffects.AttachCardFocus(PausedCollectionGrid);
            TvFocusEffects.AttachCardFocus(PausedRecommendationGrid);
            TvFocusEffects.AttachShowHide(PausedRecommendationsPanel, 0f, 32f);
            // Drawers slide in from the right edge.
            ApplyPlayerPanelOpacity();
            TvFocusEffects.AttachShowHide(SettingsSide, 32f, 0f);
            TvFocusEffects.AttachShowHide(DanmakuSettingsSide, 32f, 0f);
            TvFocusEffects.AttachShowHide(CommentSide, 32f, 0f);
            TvFocusEffects.AttachShowHide(ReplySide, 32f, 0f);
            TvFocusEffects.AttachShowHide(InteractionSide, 32f, 0f);
            SetBusy(true);
            try { await _api.InitializeAsync(); UpdateAccount(); }
            catch (Exception ex) { SetStatus("账号恢复失败：" + Friendly(ex)); }
            finally { SetBusy(false); }
            // A hidden 推荐 tab starts on the first visible section instead.
            if (_feedNavigation.Home != HomeSection.Recommendations) await SelectSectionAsync(_feedNavigation.Home);
            else await LoadFeedAsync();
            RestoreHomeGamepadFocus();
            await ShowReleaseNotesOnceAsync();
        }

        private async Task LoadFeedAsync(bool refreshRecommendations = false)
        {
            if (_liveVisible && !_feedNavigation.IsSearch) { await LoadLiveSectionAsync(); return; }
            CaptureVisibleHomeFeedPosition();
            EnsureHomeFeedAccount(refreshRecommendations);
            if (refreshRecommendations) _desktopFeedSkip.Clear();
            Cancel(ref _feedCts);
            var owner = _feedCts = new CancellationTokenSource();
            var token = owner.Token;
            var request = _feedNavigation.BeginRequest();
            if (TryRestoreCachedHomeFeed(request)) return;
            SetBusy(true);
            BeginHomeFeedReplacement();
            Videos.Clear();
            Users.Clear();
            _hasNextFeed = false;
            EmptyState.Visibility = Visibility.Visible;
            bool userMode = request.IsSearch && request.Mode == FeedSearchMode.Users;
            bool mediaMode = request.IsSearch &&
                (request.Mode == FeedSearchMode.Anime || request.Mode == FeedSearchMode.Film);
            bool articleMode = request.IsSearch && request.Mode == FeedSearchMode.Articles;
            var videoFilter = _videoSearchFilter;
            UserGrid.Visibility = userMode ? Visibility.Visible : Visibility.Collapsed;
            VideoGrid.Visibility = userMode ? Visibility.Collapsed : Visibility.Visible;
            EmptyState.Text = userMode ? "正在搜索用户…" : mediaMode ? "正在搜索剧集…" : articleMode ? "正在搜索图文…" : "正在加载视频…";
            NextPage.IsEnabled = PreviousPage.IsEnabled = false;
            long accountMid = CurrentAccountMid;
            FeedTitle.Text = request.IsSearch ? (userMode ? "用户" : mediaMode || articleMode ? SearchModeTitle(request.Mode) : "相关视频") : SectionTitle(request.Section);
            UpdateSectionButtons();
            UpdateSearchModeUi(request);
            FeedNotice.Text = "";
            FeedNotice.Visibility = Visibility.Collapsed;
            try
            {
                IReadOnlyList<VideoItem> items = Array.Empty<VideoItem>();
                IReadOnlyList<UserSearchItem> users = Array.Empty<UserSearchItem>();
                bool hasMore;
                long total = 0;
                string notice = null;
                if (userMode)
                {
                    var result = await _api.SearchUsersAsync(request.Keyword, request.Page, token);
                    users = result.Users; hasMore = result.HasMore; total = result.Total; notice = result.Notice;
                }
                else if (mediaMode)
                {
                    var result = await _api.SearchMediaAsync(request.Mode, request.Keyword, request.Page, token);
                    items = result.Items; hasMore = result.HasMore; total = result.Total; notice = result.Notice;
                }
                else if (articleMode)
                {
                    var result = await _api.SearchArticlesAsync(request.Keyword, request.Page, token);
                    items = result.Videos; hasMore = result.HasMore; total = result.Total; notice = result.Notice;
                }
                else if (request.IsSearch)
                {
                    var result = videoFilter.IsDefault ? await _api.SearchPageAsync(request.Keyword, request.Page, token)
                        : await _api.SearchFilteredVideosAsync(request.Keyword, videoFilter, request.Page, token);
                    items = result.Videos; hasMore = result.HasMore;
                    notice = result.Notice;
                    total = result.Total;
                }
                else if (request.Section != HomeSection.Recommendations)
                {
                    int region = request.Section == HomeSection.Animation ? 1 : request.Section == HomeSection.Film ? 181 : 0;
                    var result = region == 0 ? await _api.GetSectionVideosAsync(0, request.Page, token)
                        : await _api.GetSeasonCatalogAsync(region == 181, request.Page, token, region == 181 ? _filmCatalogType : 1);
                    items = result.Videos; hasMore = result.HasMore; total = result.Total; notice = result.Notice;
                }
                else
                {
                    var result = await _api.GetRecommendationsAsync(request.Page, refreshRecommendations, token);
                    items = result.Videos; hasMore = result.HasMore; notice = result.Notice;
                    token.ThrowIfCancellationRequested();
                    if (_feedCts != owner || !_feedNavigation.IsCurrent(request) || accountMid != CurrentAccountMid) return;
                    FeedTitle.Text = result.IsPersonalized ? "为你推荐" : result.IsPopularFallback ? "热门推荐" : "推荐";
                    _loadedFeedAccountMid = accountMid;
                }
                token.ThrowIfCancellationRequested();
                if (_feedCts != owner || !_feedNavigation.IsCurrent(request) || accountMid != CurrentAccountMid) return;
                if (!userMode && IsDesktop)
                {
                    items = await FillDesktopFeedRowsAsync(request, items, hasMore, videoFilter, token);
                    token.ThrowIfCancellationRequested();
                    if (_feedCts != owner || !_feedNavigation.IsCurrent(request) || accountMid != CurrentAccountMid) return;
                }
                foreach (var item in items) Videos.Add(item);
                foreach (var user in users) Users.Add(user);
                _hasNextFeed = hasMore;
                FeedNotice.Text = notice ?? "";
                FeedNotice.Visibility = string.IsNullOrWhiteSpace(notice) ? Visibility.Collapsed : Visibility.Visible;
                EmptyState.Text = !request.IsSearch ? "此页暂无视频，请稍后刷新或返回上一页。" : userMode
                    ? "没有找到相关用户，请尝试其他昵称。"
                    : mediaMode ? "没有找到相关剧集，请尝试其他关键词。"
                    : articleMode ? "没有找到相关图文，请尝试其他关键词。"
                    : !videoFilter.IsDefault ? "当前筛选条件下没有视频，可在「筛选」里放宽条件。"
                    : "没有找到相关视频。试试其他关键词，或输入 bv / av / ep / ss / md 号。";
                int count = userMode ? users.Count : items.Count;
                EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
                SetStatus(userMode ? "已找到 " + count + " 位用户" + (total > 0 ? " · 共 " + total + " 位" : "")
                    : mediaMode ? "已找到 " + count + " 个剧集" + (total > 0 ? " · 共 " + total + " 个" : "")
                    : articleMode ? "已找到 " + count + " 篇图文" + (total > 0 ? " · 共 " + total + " 篇" : "")
                    : "已加载 " + count + " 个视频");
                RememberHomeFeedPage(request, accountMid, items, hasMore, notice);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && _feedCts == owner && _feedNavigation.IsCurrent(request) && accountMid == CurrentAccountMid)
                {
                    EmptyState.Text = "加载失败\n" + Friendly(ex) + "\n可按下方「刷新」重试。";
                    SetStatus((userMode ? "用户搜索失败：" : mediaMode ? "剧集搜索失败：" : articleMode ? "图文搜索失败：" : "视频加载失败：") + Friendly(ex));
                }
            }
            finally
            {
                SetBusy(false);
                if (_feedCts == owner && _feedNavigation.IsCurrent(request) && accountMid == CurrentAccountMid)
                {
                    PageLabel.Text = "第 " + request.Page + " 页";
                    PreviousPage.IsEnabled = request.Page > 1;
                    NextPage.IsEnabled = _hasNextFeed;
                    CompleteHomeFeedReplacement();
                }
            }
        }

        private void UpdateSearchModeUi(FeedRequest request)
        {
            SearchQueryLabel.Visibility = request.IsSearch ? Visibility.Visible : Visibility.Collapsed;
            SearchModes.Visibility = request.IsSearch ? Visibility.Visible : Visibility.Collapsed;
            var selected = AppTheme.Brush(255, 251, 114, 153);
            var normal = AppTheme.Brush(255, 37, 41, 56);
            var darkText = AppTheme.Brush(255, 17, 19, 29);
            var lightText = AppTheme.Brush(Windows.UI.Colors.White);
            Button[] modeButtons = { SearchVideosButton, SearchAnimeButton, SearchFilmButton, SearchCreatorButton, SearchArticlesButton };
            int active = request.Mode == FeedSearchMode.Videos ? 0 : request.Mode == FeedSearchMode.Anime ? 1
                : request.Mode == FeedSearchMode.Film ? 2 : request.Mode == FeedSearchMode.Articles ? 4 : 3;
            UpdateSearchFilterButton(request.Mode == FeedSearchMode.Videos);
            for (int i = 0; i < modeButtons.Length; ++i)
            {
                bool on = i == active;
                modeButtons[i].Background = on ? selected : normal;
                modeButtons[i].Foreground = on ? darkText : lightText;
            }
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(SearchVideosButton, "相关视频" + (active == 0 ? "，已选择" : ""));
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(SearchAnimeButton, "动漫" + (active == 1 ? "，已选择" : ""));
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(SearchFilmButton, "影视" + (active == 2 ? "，已选择" : ""));
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(SearchCreatorButton, "用户" + (active == 3 ? "，已选择" : ""));
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(SearchArticlesButton, "图文" + (active == 4 ? "，已选择" : ""));
        }

        private static string SearchModeTitle(FeedSearchMode mode)
        {
            if (mode == FeedSearchMode.Anime) return "动漫";
            if (mode == FeedSearchMode.Film) return "影视";
            if (mode == FeedSearchMode.Articles) return "图文";
            return "相关视频";
        }

        private async Task SelectSearchModeAsync(FeedSearchMode mode)
        {
            if (_feedNavigation.SelectSearchMode(mode)) await LoadFeedAsync();
        }

        private async Task SearchAsync()
        {
            var query = SearchInput.Text.Trim();
            if (query.Length == 0) { await ShowSearchInputAsync(); return; }
            var mode = !_watching && !_creatorVisible && !_libraryVisible && _feedNavigation.IsSearch ? _feedNavigation.Mode : FeedSearchMode.Videos;
            HideLiveSection();
            ClearAccountLibraryNavigation();
            ClearCreatorNavigation();
            ++_textInputRequest;
            _inputPane.TryHide();
            string dolbyVisionTest;
            if (TryParseDolbyVisionTest(query, out dolbyVisionTest)) { await ShowDolbyVisionTestAsync(dolbyVisionTest); return; }
            if (TrySetDolbyVisionHlgTarget(query)) return;
            if (await TryOpenBiliIdAsync(query, mode == FeedSearchMode.Videos)) return;
            SearchHistoryStore.Record(query);
            if (!string.Equals(query, _feedNavigation.Keyword, StringComparison.Ordinal)) _videoSearchFilter = VideoSearchFilter.Default;
            _feedNavigation.Search(query, mode);
            if (_watching || HomeView.Visibility != Visibility.Visible) GoHome();
            SearchQueryLabel.Text = query;
            await LoadFeedAsync();
        }

        // Returns false to fall back to an ordinary keyword search: no id in
        // the query, or the id could not be resolved (nonexistent, API error).
        private async Task<bool> TryOpenBiliIdAsync(string query, bool videoMode)
        {
            string kind, bvid;
            long id;
            if (!SearchIdParser.TryParse(query, videoMode, out kind, out bvid, out id)) return false;

            SetStatus("正在打开 " + (bvid ?? kind + id) + "…");
            AccountLibraryItem episode = null;
            AccountLibraryItem season = null;
            try
            {
                if (bvid == null && kind == "av") bvid = await _api.ResolveBvidAsync(id);
                else if (kind == "ep")
                {
                    var detail = await _api.GetPublicSeasonDetailAsync(0, id);
                    episode = detail.Episodes.FirstOrDefault(item => item.EpisodeId == id);
                    if (episode == null && detail.Episodes.Count == 1) episode = detail.Episodes[0];
                    if (episode == null) return false;
                }
                else if (kind == "ss" || kind == "md")
                {
                    long seasonId = kind == "md" ? await _api.ResolveSeasonIdByMediaIdAsync(id) : id;
                    var detail = await _api.GetPublicSeasonDetailAsync(seasonId);
                    if (detail.Episodes.Count == 0) return false;
                    season = new AccountLibraryItem
                    {
                        Key = "season:" + seasonId, IsSeason = true, SeasonId = seasonId,
                        Title = detail.Title, CoverUrl = detail.CoverUrl
                    };
                }
                if (bvid == null && episode == null && season == null) return false;
            }
            catch (OperationCanceledException) { return true; }
            catch (Exception) { return _disposed; }

            try
            {
                if (episode != null) await PlaySelectedEpisodeAsync(episode);
                else if (season != null) await ShowEpisodeChoicesAsync(season);
                else await OpenVideoAsync(bvid);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!_disposed) SetStatus("打开失败：" + Friendly(ex));
            }
            return true;
        }

        private async Task OpenVideoAsync(string bvid, string title = null, CreatorPlaybackBookmark bookmark = null)
        {
            // A Dolby Vision choice belongs to the video it was made on.
            if (_preferredQuality == DolbyVisionQuality && bookmark == null) _preferredQuality = _qualityBeforeDolbyVision;
            // The per-video codec choice belongs to the video it was made on;
            // the next video starts from the preference in 设置 again.
            _videoCodecOverride = null;
            ClosePausedRecommendations(false, true);
            CaptureVisibleHomeFeedPosition();
            StopSectionMotion();
            CancelManualGamepadScroll();
            HideLiveSection();
            long previousEpisodeId = _playingEpisodeItem?.EpisodeId ?? 0;
            _playingEpisodeItem = bookmark?.Episode;
            ++_textInputRequest;
            Cancel(ref _watchCts);
            Cancel(ref _partCts);
            Cancel(ref _qualityCts);
            _qualityRequestNotice = "";
            // Consecutive videos share the current playback display mode.
            // PrepareSourceDisplayAsync will change EOTF/resolution if needed;
            // returning to the home surface still restores the dashboard mode.
            StopMedia(!_watching);
            _wantsPlayback = _resumeAfterOpen = bookmark?.Playing ?? true;
            _restorePosition = bookmark?.Position;
            var owner = _watchCts = new CancellationTokenSource();
            var token = owner.Token;
            _watching = true;
            if (_requestedBvid != bvid || previousEpisodeId != (_playingEpisodeItem?.EpisodeId ?? 0))
            {
                _requestedTitle = null;
                CommentInput.Text = "";
            }
            _requestedBvid = bvid;
            if (!string.IsNullOrWhiteSpace(title)) _requestedTitle = title;
            _video = null;
            Cancel(ref _replyCts);
            _viewingReplies = _loadingReplies = _replyHasMore = false;
            _replyRoot = null; _replyPage = 0; Replies.Clear(); ReplyRootCard.Item = null;
            _commentActionCard = null; _commentActionReturn = null;
            _replyComposerTarget = null; _replyDrafts.Clear(); ReplyCommentInput.Text = "";
            _currentCid = 0;
            _commentPage = 0;
            _commentCursor = "";
            _lastCommentResult = null;
            _commentsNeedRetry = _commentsLoadFailed = _refreshCommentsAfterLoad = _postingComment = false;
            _loadingComments = false;
            HomeView.Visibility = Visibility.Collapsed;
            WatchView.Visibility = Visibility.Visible;
            Header.Visibility = Footer.Visibility = Visibility.Collapsed;
            Root.Padding = new Thickness(0);
            _playerUi.Reset(DateTimeOffset.UtcNow);
            _playerInput.Reset();
            ApplyPlayerUi();
            PlayerSurface.Focus(FocusState.Programmatic);
            _playback = null;
            QualityOptions.Children.Clear();
            QualityHint.Text = "正在读取此视频可用的画质…";
            QualityButton.Content = "画质";
            VideoTitle.Text = _requestedTitle ?? "正在读取视频…";
            VideoOwner.Text = bvid + " · 正在读取视频信息…";
            VideoOwnerAvatar.Url = "";
            VideoOwnerButton.IsEnabled = false;
            InteractionButton.IsEnabled = false;
            PlaybackError.Text = "";
            ErrorPanel.Visibility = Visibility.Collapsed;
            OfficialVideoButton.Visibility = Visibility.Collapsed;
            HidePreviewPaywall(); HideAutoNextNotice();
            _sourceLoading = true;
            UpdatePlaybackUi();
            CommentInput.IsEnabled = SendCommentButton.IsEnabled = false;
            WriteReplyCommentButton.IsEnabled = RefreshCommentsButton.IsEnabled = false;
            CommentLoginButton.Visibility = Visibility.Collapsed;
            CommentBusy.IsActive = false;
            UpdateAccount();
            Comments.Clear();
            CommentTitle.Text = "评论";
            CommentHint.Text = "视频信息就绪后加载评论…";
            MoreCommentsButton.Content = "加载更多评论";
            MoreCommentsButton.IsEnabled = false;
            UpdateCurrentPartUi();
            SetStatus("");
            SetBusy(true);
            try
            {
                var video = _playingEpisodeItem != null ? EpisodeVideoDetail(_playingEpisodeItem) : await GetVideoOrOfflineAsync(bvid, token);
                token.ThrowIfCancellationRequested();
                if (bookmark?.CollectionEpisodes?.Any(episode => episode.Bvid == video.Bvid) == true)
                    video.CollectionEpisodes = bookmark.CollectionEpisodes;
                _video = video;
                ResetPlayingSeason();
                if (_playingEpisodeItem != null) _ = EnsurePlayingSeasonAsync();
                _requestedTitle = video.Title;
                VideoTitle.Text = video.Title;
                VideoOwner.Text = (_playingEpisodeItem == null ? "UP · " : "剧集 · ") + video.Owner + "    " + video.PlayText;
                VideoOwnerAvatar.Url = video.OwnerAvatarUrl;
                VideoOwnerButton.IsEnabled = video.OwnerMid > 0;
                InteractionButton.IsEnabled = video.Aid > 0;
                CommentInput.IsEnabled = SendCommentButton.IsEnabled = true;
                WriteReplyCommentButton.IsEnabled = true;
                CommentTitle.Text = video.ReplyCount.HasValue ? "评论 · " + video.ReplyCount.Value : "评论";
                UpdateAccount();
                long startCid = bookmark != null && video.Parts.Any(part => part.Cid == bookmark.Cid) ? bookmark.Cid : video.Cid;
                _commentPage = 0;
                if (bookmark != null)
                {
                    _restorePosition = bookmark.Position;
                    _wantsPlayback = _resumeAfterOpen = bookmark.Playing && !_libraryVisible && !_creatorVisible;
                }
                bool restore = bookmark != null;
                // Opening a video from home, search or a collection continues
                // where this account last stopped, like the website.
                if (_playingEpisodeItem == null && (bookmark == null || (bookmark.Position <= TimeSpan.Zero && bookmark.Episode == null)))
                {
                    var resume = await LoadResumePointAsync(video, token);
                    token.ThrowIfCancellationRequested();
                    var part = resume == null ? null : video.Parts.FirstOrDefault(item => item.Cid == resume.Cid);
                    if (part != null && (bookmark == null || bookmark.Cid <= 0 || bookmark.Cid == resume.Cid)
                        && resume.Position.TotalSeconds >= 5
                        && (part.DurationSeconds <= 0 || resume.Position.TotalSeconds < part.DurationSeconds - 10))
                    {
                        startCid = resume.Cid; _restorePosition = resume.Position; restore = true;
                        SetStatus("已从上次看到的 " + MediaTimeFormatter.Format(resume.Position) + " 继续播放");
                    }
                }
                await Task.WhenAll(LoadPartAsync(startCid, bookmark?.Quality, restore), LoadCommentsAsync(true, owner));
                if (!token.IsCancellationRequested && !_creatorVisible && !_libraryVisible && !_dialogOpen && _playerUi.Drawer == PlayerDrawer.None)
                {
                    if (_playerInput.Mode == PlayerInputMode.Controls) FocusPlayerInput();
                    else PlayerSurface.Focus(FocusState.Programmatic);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    VideoTitle.Text = _requestedTitle ?? "视频读取失败";
                    VideoOwner.Text = bvid + " · 视频信息读取失败";
                    PlaybackError.Text = PlaybackFailureText(ex);
                    ErrorPanel.Visibility = Visibility.Visible;
                    ShowControls();
                    OfficialVideoButton.Visibility = Visibility.Visible;
                    CommentHint.Text = "视频信息读取失败。请先重试读取视频，再加载评论。";
                    MoreCommentsButton.Content = "等待视频信息";
                    _sourceLoading = false;
                    UpdatePlaybackUi();
                    SetStatus("视频读取失败：" + Friendly(ex));
                    ErrorRetryButton.Focus(FocusState.Programmatic);
                }
            }
            finally { SetBusy(false); }
        }

        private async Task LoadPartAsync(long cid, int? quality = null, bool preservePosition = false, PlaybackInfo preparedPlayback = null,
            bool routeRecovery = false)
        {
            if (_video == null || _watchCts == null) return;
            bool audioOnly = _inBackground && _backgroundAudio && !string.IsNullOrEmpty((preparedPlayback ?? _playback)?.DashManifest);
            bool paywallRetry = _paywallRetry;
            _paywallRetry = false;
            _playbackIsPreview = false;
            Cancel(ref _qualityCts);
            _qualityRequestNotice = "";
            // A second quality change during loading must retain the first change's resume target.
            TimeSpan position = preservePosition ? _restorePosition ?? _media.PlaybackSession.Position : TimeSpan.Zero;
            bool resume = !_libraryVisible && !_creatorVisible
                && (!preservePosition || (_restorePosition.HasValue ? _resumeAfterOpen : _wantsPlayback));
            Cancel(ref _partCts);
            var owner = _partCts = CancellationTokenSource.CreateLinkedTokenSource(_watchCts.Token);
            var token = owner.Token;
            int generation = ++_partGeneration;
            bool newPart = _currentCid != cid;
            if (newPart) ResetSubtitles();
            _currentCid = cid;
            if (newPart) AutoEnableSubtitles(cid);
            UpdateCurrentPartUi();
            StopMedia(false);
            ResetPlaybackRecovery(routeRecovery);
            _restorePosition = position;
            _resumeAfterOpen = resume;
            _wantsPlayback = resume;
            PlaybackError.Text = "";
            ErrorPanel.Visibility = Visibility.Collapsed;
            OfficialVideoButton.Visibility = Visibility.Collapsed;
            HidePreviewPaywall(); HideAutoNextNotice();
            _sourceLoading = true;
            var downloadSpeed = _activeDownloadSpeed = new DownloadSpeedMeter();
            UpdatePlaybackUi();
            var video = new VideoDetail { Aid = _video.Aid, Bvid = _video.Bvid, Cid = cid };
            if (!audioOnly) _ = StartDanmakuMaskAsync(video, generation, token);
            var danmakuTask = audioOnly ? Task.CompletedTask : LoadDanmakuAsync(cid, generation, token);
            HttpRandomAccessStream pendingStream = null;
            AdaptivePlaybackSource pendingAdaptive = null;
            try
            {
                var offlineEntry = preparedPlayback == null ? OfflinePlaybackEntry(_video.Bvid, cid, quality, preservePosition) : null;
                var playback = preparedPlayback ?? (offlineEntry != null ? CreateOfflinePlayback(offlineEntry)
                    : await GetOnlineOrOfflinePlaybackAsync(video, quality ?? _preferredQuality, token));
                token.ThrowIfCancellationRequested();
                bool previewOnly = playback.IsPreview;
                if (paywallRetry && previewOnly)
                {
                    // Still not purchased: keep the prompt instead of replaying the preview's end.
                    if (_partCts != owner || generation != _partGeneration || _disposed) return;
                    await ShowPreviewPaywallAsync(position, "尚未检测到购买。");
                    return;
                }
                if (!audioOnly) playback = await PrepareSourceDisplayAsync(playback, token);
                token.ThrowIfCancellationRequested();
                if (_partCts != owner || generation != _partGeneration || _disposed) return;
                if (!routeRecovery && string.IsNullOrEmpty(playback.OfflineEntryId))
                {
                    RecordPlaybackTrack("route-probe-start", playback);
                    await PreparePlaybackRoutesAsync(playback, token);
                    RecordPlaybackTrack("route-probe-ready", playback);
                }
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(playback.OfflineEntryId))
                {
                    playback = await OpenOfflineSourceAsync(playback, token);
                    token.ThrowIfCancellationRequested();
                    if (_partCts != owner || generation != _partGeneration || _disposed) return;
                }
                else if (UsesSplitHdrTransport(playback, audioOnly))
                {
                    RecordPlaybackTrack("split-source-open-attempt", playback);
                    HttpRandomAccessStream audioStream = null;
                    try
                    {
                        pendingStream = await OpenSplitVideoStreamAsync(playback, downloadSpeed, generation, token);
                        pendingStream.ReadAheadBlocks = 16;
                        audioStream = await OpenSplitStreamAsync(playback.DashAudioUrls, new DownloadSpeedMeter(), token);
                        audioStream.ReadAheadBlocks = 2;
                        await AttachRandomAccessIndexAsync(pendingStream, "video", playback, token);
                        await AttachRandomAccessIndexAsync(audioStream, "audio", playback, token);
                        token.ThrowIfCancellationRequested();
                        if (_partCts != owner || generation != _partGeneration || _disposed) return;
                        _stream = pendingStream;
                        pendingStream = null;
                        if (playback.DolbyVisionHlgFfmpeg)
                        {
                            _source = await CreateFfmpegVideoSourceAsync(_stream, playback, token);
                            if (_source == null && playback.DolbyVisionRpuForward)
                            {
                                playback = DolbyVisionRpuFallback(playback, "open-failed");
                                _source = await CreateFfmpegVideoSourceAsync(_stream, playback, token);
                            }
                            if (_source == null) playback = await FallBackFromFfmpegAsync(_stream, playback, token);
                        }
                        else if (PrefersFfmpegDecoder(playback))
                        {
                            _source = await CreateFfmpegVideoSourceAsync(_stream, playback, token);
                            if (_source == null) { _stream.Seek(0); RecordPlaybackTrack("ffmpeg-decoder-fallback", playback, " to=system"); }
                        }
                        if (_source == null) _source = MediaSource.CreateFromStream(_stream, "video/mp4");
                        _splitAudio = new SplitAudioFollower(_media, audioStream);
                        audioStream = null;
                        _splitAudio.Failed += detail => PlaybackDiagnosticsLog.Record("split-audio-failed generation=" + generation + " error=" + detail);
                        RecordPlaybackTrack("split-source-open-ready", playback, " transport=split-mp4");
                    }
                    finally { audioStream?.Dispose(); }
                }
                else if (!string.IsNullOrEmpty(playback.DashManifest))
                {
                    var attempted = new HashSet<PlaybackInfo>();
                    while (true)
                    {
                        if (attempted.Count >= 16 || !attempted.Add(playback))
                            throw new InvalidOperationException("兼容播放源已尝试完毕，请选择其他画质。");
                        try
                        {
                            RecordPlaybackTrack("source-open-attempt", playback);
                            pendingAdaptive = await AdaptivePlaybackSource.OpenAsync(audioOnly ? DashManifestBuilder.AudioOnly(playback.DashManifest) : playback.DashManifest,
                                audioOnly ? null : playback.DashVideoUrls, playback.DashAudioUrls, downloadSpeed, _playbackRouteOffset, token,
                                !audioOnly && NetworkAccelerationSettings.Enabled && _nativeAccelerationRecoveryWatch != _watchCts,
                                AppVersionInfo.IsTestBuild
                                    ? new Action<string>(detail => PlaybackDiagnosticsLog.RecordRange("dash generation=" + generation + " " + detail))
                                    : null);
                            RecordPlaybackTrack("source-open-ready", playback, " " + pendingAdaptive.TransportDiagnostic);
                            break;
                        }
                        catch (Exception error) when (!token.IsCancellationRequested && !(error is OutOfMemoryException))
                        {
                            var failed = playback;
                            var fallback = NativePlaybackFallback(failed);
                            RecordPlaybackTrack("source-open-failed", failed, " hresult=" + error.HResult.ToString("X8"));
                            if (fallback == null || attempted.Contains(fallback) || attempted.Count >= 16) throw;
                            playback = fallback;
                            bool audioFallback = ReferenceEquals(playback, failed.AudioFallback);
                            failed.AudioFallback = failed.CodecFallback = null;
                            playback.QualityFailure = PlaybackQualityFailure.PlaybackFailed;
                            playback.QualityNotice = "原轨道无法打开，正在尝试实际 " + playback.Quality + " 的另一条兼容播放源。";
                            if (audioFallback) playback.AudioNotice = EnhancedAudioFallbackNotice(failed, true);
                            if (!audioOnly) playback = await PrepareSourceDisplayAsync(playback, token);
                            token.ThrowIfCancellationRequested();
                            await PreparePlaybackRoutesAsync(playback, token);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    if (_partCts != owner || generation != _partGeneration || _disposed) return;
                    _adaptivePlayback = pendingAdaptive;
                    _adaptivePlayback.DownloadDiagnostic += detail => PlaybackDiagnosticsLog.Record("dash generation=" + generation + " " + detail);
                    pendingAdaptive = null;
                    _source = _adaptivePlayback.Source;
                }
                else
                {
                    // Only use MP4 URLs provided by the playback API. DASH uses
                    // the native downloader so its audio/video buffers stay in sync.
                    var candidates = Mp4PlaybackUrls(playback);
                    if (candidates.Count == 0) throw new InvalidOperationException("没有可用的播放地址。");
                    var urls = candidates.Skip(_playbackRouteOffset % candidates.Count)
                        .Concat(candidates.Take(_playbackRouteOffset % candidates.Count));
                    Exception lastError = null;
                    foreach (var url in urls)
                    {
                        try
                        {
                            pendingStream = await HttpRandomAccessStream.OpenAsync(new Uri(url), downloadSpeed, token);
                            _playbackRouteOffset = candidates.IndexOf(url);
                            break;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex) { lastError = ex; }
                    }
                    if (pendingStream == null) throw lastError ?? new InvalidOperationException("没有可用的播放地址。");
                    token.ThrowIfCancellationRequested();
                    if (_partCts != owner || generation != _partGeneration || _disposed) return;
                    _stream = pendingStream;
                    pendingStream = null;
                    _source = MediaSource.CreateFromStream(_stream, "video/mp4");
                }
                _playback = playback;
                _playbackIsPreview = previewOnly;
                _audioOnlyPlayback = audioOnly;
                UpdateQualities();
                PrepareVideoPicture();
                _media.Source = audioOnly ? (IMediaPlaybackSource)_source : CreateFrameRateValidationPlaybackSource(_source, playback, generation, _ffmpegItem);
                if (AppVersionInfo.IsTestBuild && playback.DolbyVisionRpuForward && !audioOnly) WatchDolbyVisionRpu(playback, generation);
                // Start only after MediaOpened applies the previous position and pause state.
                SetStatus(previewOnly ? "此片需在 B 站付费购买，正在播放试看片段"
                    : string.IsNullOrWhiteSpace(playback.QualityNotice) ? "正在连接 · " + playback.Quality : playback.QualityNotice);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && _partCts == owner && generation == _partGeneration)
                {
                    await ResetPlaybackDisplayAsync();
                    if (token.IsCancellationRequested || _partCts != owner || generation != _partGeneration || _disposed) return;
                    PlaybackError.Text = PlaybackFailureText(ex);
                    ErrorPanel.Visibility = Visibility.Visible;
                    ShowControls();
                    OfficialVideoButton.Visibility = Visibility.Visible;
                    SetStatus("播放失败：" + Friendly(ex));
                }
            }
            finally
            {
                pendingStream?.Dispose();
                pendingAdaptive?.Dispose();
                if (generation == _partGeneration && _media.Source == null) { _sourceLoading = false; UpdatePlaybackUi(); }
                await danmakuTask;
            }
        }

        private async Task LoadDanmakuAsync(long cid, int generation, CancellationToken token)
        {
            try
            {
                var cached = await OfflineCache.LoadDanmakuAsync(OfflineCache.Instance.FindCompleted(_video?.Bvid ?? "", cid));
                var items = cached ?? await _api.GetDanmakuAsync(cid, token);
                if (!token.IsCancellationRequested && generation == _partGeneration) { Danmaku.Load(items); DanmakuBurst.Load(items); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) SetStatus("弹幕加载失败：" + Friendly(ex));
            }
        }

        private async Task LoadCommentsAsync(bool reset, CancellationTokenSource owner = null)
        {
            owner = owner ?? _watchCts;
            if (_video == null || owner == null || owner.IsCancellationRequested || _watchCts != owner) return;
            if (_loadingComments)
            {
                if (reset) _refreshCommentsAfterLoad = true;
                return;
            }
            if (!reset && _commentPage > 0 && string.IsNullOrWhiteSpace(_commentCursor)) return;
            var token = owner.Token;
            long aid = _video.Aid;
            string cursor = reset ? "" : _commentCursor;
            _loadingComments = true;
            MoreCommentsButton.IsEnabled = false;
            RefreshCommentsButton.IsEnabled = false;
            CommentBusy.IsActive = true;
            CommentHint.Text = Comments.Count > 0 ? "正在更新评论…" : "正在加载评论…";
            MoreCommentsButton.Content = "正在加载…";
            try
            {
                var result = await _api.GetCommentsAsync(aid, cursor, token);
                token.ThrowIfCancellationRequested();
                if (_disposed || _watchCts != owner || _video?.Aid != aid) return;
                _commentPages.Accept(result, cursor, reset, Comments);
                if (reset) Comments.Clear();
                foreach (var item in result.Items) if (!Comments.Any(x => x.Id == item.Id)) Comments.Add(item);
                _commentPage = reset ? 1 : _commentPage + 1;
                _commentCursor = result.NextCursor;
                _lastCommentResult = result;
                _commentsLoadFailed = false;
                ApplyCommentPresentation();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && _watchCts == owner && _video?.Aid == aid)
                {
                    // Retrying a failed later page keeps its original cursor;
                    // only a failed refresh should restart from the first page.
                    _commentsNeedRetry = reset;
                    _commentsLoadFailed = true;
                    CommentHint.Text = "评论未能加载：" + Friendly(ex);
                    MoreCommentsButton.IsEnabled = true;
                    MoreCommentsButton.Content = "重试加载评论";
                    CommentLoginButton.Visibility = _api.IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;
                }
            }
            finally
            {
                if (_watchCts == owner && _video?.Aid == aid)
                {
                    _loadingComments = false;
                    CommentBusy.IsActive = false;
                    RefreshCommentsButton.IsEnabled = true;
                    if (_refreshCommentsAfterLoad)
                    {
                        _refreshCommentsAfterLoad = false;
                        await LoadCommentsAsync(true, owner);
                    }
                }
            }
        }

        private async void CommentReplies_Requested(object sender, CommentRepliesRequestedEventArgs args)
        {
            if (IgnorePlayerClick()) return;
            await OpenReplyThreadAsync(args.Comment);
        }

        private async Task OpenReplyThreadAsync(CommentItem comment)
        {
            if (_video == null || _watchCts == null || _watchCts.IsCancellationRequested || comment == null) return;
            Cancel(ref _replyCts);
            var owner = _replyCts = CancellationTokenSource.CreateLinkedTokenSource(_watchCts.Token);
            _replyRoot = comment; _replyPage = 0; _replyHasMore = true; _loadingReplies = false;
            _commentActionCard = null; _commentActionReturn = null;
            _viewingReplies = true;
            Replies.Clear();
            foreach (var item in _replyRoot.Replies) Replies.Add(item);
            ReplyRootCard.Item = _replyRoot;
            SelectReplyComposerTarget(_replyRoot);
            RepliesTitle.Text = _replyRoot.ReplyCount > 0 ? "回复 · " + _replyRoot.ReplyCount : "回复";
            ApplyPlayerUi();
            FocusGamepadControl(ReplyRootCard);
            await LoadRepliesAsync(owner);
        }

        private async Task LoadRepliesAsync(CancellationTokenSource owner = null)
        {
            owner = owner ?? _replyCts;
            if (owner == null || owner.IsCancellationRequested || owner != _replyCts
                || _replyRoot == null || _video == null || _loadingReplies || !_replyHasMore) return;
            var token = owner.Token;
            long aid = _video.Aid, root = _replyRoot.Id;
            int page = _replyPage + 1;
            _loadingReplies = true;
            RepliesBusy.IsActive = true;
            MoreRepliesButton.IsEnabled = false;
            MoreRepliesButton.Content = "正在加载…";
            RepliesHint.Text = Replies.Count > 0 ? "已有 " + Replies.Count + " 条回复，正在读取…" : "正在加载回复…";
            try
            {
                var result = await _api.GetCommentRepliesAsync(aid, root, page, token);
                token.ThrowIfCancellationRequested();
                if (owner != _replyCts || _video?.Aid != aid || _replyRoot?.Id != root) return;
                if (page == 1 && result.Items.Count == 0 && _replyRoot.ReplyCount > 0)
                    throw new BilibiliApiException(-1, "B站暂未返回回复内容，请稍后重试；这不代表没有回复。");
                if (page > 1 && result.Items.Count > 0 && result.Items.All(item => Replies.Any(existing => existing.Id == item.Id)))
                    throw new BilibiliApiException(-1, "B站未返回新的回复，请稍后重试。");
                if (page == 1) Replies.Clear();
                foreach (var item in result.Items) if (!Replies.Any(existing => existing.Id == item.Id)) Replies.Add(item);
                _replyPage = page; _replyHasMore = result.HasMore;
                if (result.TotalKnown) RepliesTitle.Text = "回复 · " + result.Total;
                RepliesHint.Text = "已加载 " + Replies.Count + " 条回复。" + result.Notice;
                MoreRepliesButton.Content = result.HasMore ? "加载更多回复" : result.IsPartial
                    ? "刷新回复" : result.TotalKnown && Replies.Count >= result.Total ? "已加载全部回复" : "当前可用回复已加载";
                // Partial results can be refreshed; never invent a missing next page.
                MoreRepliesButton.IsEnabled = result.HasMore || result.IsPartial;
                if (result.IsPartial) MoreRepliesButton.Tag = "refresh"; else MoreRepliesButton.Tag = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && owner == _replyCts)
                {
                    RepliesHint.Text = "回复加载失败：" + Friendly(ex)
                        + (page == 1 && Replies.Count > 0 ? " 当前保留回复预览。" : "");
                    MoreRepliesButton.Content = "重试加载回复";
                    MoreRepliesButton.Tag = null;
                    MoreRepliesButton.IsEnabled = true;
                }
            }
            finally
            {
                if (owner == _replyCts) { _loadingReplies = false; RepliesBusy.IsActive = false; }
            }
        }

        private void ReturnToMainComments()
        {
            _commentActionCard = null; _commentActionReturn = null;
            Cancel(ref _replyCts);
            _viewingReplies = _loadingReplies = false;
            RepliesBusy.IsActive = false;
            ApplyPlayerUi();
            int index = _replyRoot == null ? -1 : Comments.IndexOf(_replyRoot);
            if (index >= 0) FocusGamepadListItem(CommentList, index, true);
            else if (!CommentList.Focus(FocusState.Programmatic)) CommentsCloseButton.Focus(FocusState.Programmatic);
        }

        private void RepliesBack_Click(object sender, RoutedEventArgs args) { if (!IgnorePlayerClick()) ReturnToMainComments(); }
        private async void MoreReplies_Click(object sender, RoutedEventArgs args)
        {
            if (IgnorePlayerClick()) return;
            if ((string)MoreRepliesButton.Tag == "refresh")
            { _replyPage = 0; _replyHasMore = true; MoreRepliesButton.Tag = null; }
            await LoadRepliesAsync();
        }

        private void ApplyCommentPresentation()
        {
            if (_lastCommentResult == null || _video == null) return;
            var state = CommentPresentation.Create(_lastCommentResult, Comments.Count, _video.ReplyCount);
            _commentsNeedRetry = state.CanRetry;
            CommentTitle.Text = state.Title;
            CommentHint.Text = state.Hint;
            MoreCommentsButton.Content = state.MoreText;
            MoreCommentsButton.IsEnabled = state.CanLoadMore || state.CanRetry;
            CommentInput.IsEnabled = WriteReplyCommentButton.IsEnabled = state.CanWrite;
            ReplyCommentInput.IsEnabled = state.CanWrite;
            SendReplyCommentButton.IsEnabled = state.CanWrite && !_postingComment;
            SendCommentButton.IsEnabled = state.CanWrite && !_postingComment;
            CommentLoginButton.Visibility = !_api.IsLoggedIn && !_lastCommentResult.IsClosed
                && (_lastCommentResult.IsPartial || _commentsNeedRetry) ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void SendComment_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            if (_video == null || _postingComment || _lastCommentResult?.IsClosed == true) return;
            var text = CommentInput.Text.Trim();
            if (text.Length == 0) { SetStatus("请输入评论内容"); return; }
            if (!_api.IsLoggedIn) { await ShowLoginAsync(); return; }
            var owner = _watchCts;
            var token = owner.Token;
            long aid = _video.Aid;
            _postingComment = true;
            SendCommentButton.IsEnabled = false;
            try
            {
                await _api.PostCommentAsync(aid, text, token);
                if (_watchCts == owner && !token.IsCancellationRequested)
                {
                    CommentInput.Text = "";
                    SetStatus("评论已提交，展示以 Bilibili 的处理结果为准");
                    // Refresh from the server: moderation may delay publication.
                    await LoadCommentsAsync(true, owner);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { SetStatus("评论发布未确认：" + Friendly(ex) + "；请刷新后确认再试"); }
            finally
            {
                if (_watchCts == owner)
                {
                    _postingComment = false;
                    SendCommentButton.IsEnabled = _lastCommentResult?.IsClosed != true;
                    UpdateAccount();
                }
            }
        }

        private async Task ShowLoginAsync()
        {
            if (_disposed || _dialogOpen) return;
            DisablePointerCursor();
            _dialogOpen = true;
            try
            {
                using (var dialog = new AccountLoginDialog(_api, RenderQrAsync))
                {
                    _activeLoginDialog = dialog;
                    dialog.Closed += (sender, args) => _lastBack = DateTimeOffset.UtcNow;
                    await dialog.ShowAsync();
                }
            }
            finally
            {
                _activeLoginDialog = null;
                _dialogOpen = false;
                UpdateAccount();
                RestoreNavigationFocus();
            }
            if (_api.IsLoggedIn)
            {
                SetStatus("登录成功，欢迎 " + (_api.CurrentUser?.Name ?? "回来"));
                await Task.WhenAll(RefreshPlaybackQualitiesAsync(), LoadCommentsAsync(true), RefreshHomeForAccountAsync());
            }
        }

        private static async Task<BitmapImage> RenderQrAsync(string url)
        {
            using (var generator = new QRCodeGenerator())
            using (var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M))
            using (var code = new PngByteQRCode(data))
            using (var memory = new InMemoryRandomAccessStream())
            {
                await memory.WriteAsync(code.GetGraphic(8).AsBuffer());
                memory.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(memory);
                return bitmap;
            }
        }

        private async void Account_Click(object sender, RoutedEventArgs e)
        {
            if (!IgnorePlayerClick()) await OpenAccountAsync();
        }

        private async Task OpenAccountAsync()
        {
            if (_disposed || _dialogOpen || _inputPaneVisible) return;
            if (!_api.IsLoggedIn) { await ShowLoginAsync(); return; }
            await ShowAccountLibraryAsync();
        }

        private readonly AvatarView _homeAccountAvatar = new AvatarView { Width = 40, Height = 40 };
        private readonly AvatarView _watchAccountAvatar = new AvatarView { Width = 40, Height = 40 };

        private void UpdateAccountButton(Button button, AvatarView avatar)
        {
            bool loggedIn = _api.IsLoggedIn;
            avatar.Url = loggedIn ? _api.CurrentUser.AvatarUrl : "";
            button.Content = loggedIn ? (object)avatar : "登录";
            button.Padding = loggedIn ? new Thickness(4) : new Thickness(16, 10, 16, 10);
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, loggedIn ? "个人中心，" + _api.CurrentUser.Name : "扫码登录");
        }

        private void UpdateAccount()
        {
            AccountPlaybackHistoryChanged();
            if (_libraryAccountMid > 0 && _libraryAccountMid != CurrentAccountMid) ClearAccountLibraryNavigation(true);
            UpdateAccountButton(AccountButton, _homeAccountAvatar);
            if (!_watching && SocialSettings.Enabled) { var _ = RefreshMessageUnreadAsync(); }
            UpdateAccountButton(WatchAccountButton, _watchAccountAvatar);
            QualityAccountButton.Visibility = _api.IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;
            if (_api.IsLoggedIn) CommentLoginButton.Visibility = Visibility.Collapsed;
            CommentInput.PlaceholderText = _watching && _video == null ? "视频信息就绪后可发布评论" : _api.IsLoggedIn ? "留下你的评论…" : "留下你的评论（需登录）";
            UpdateDanmakuAccount();
            RefreshCommentReactionCards();
        }

        private long CurrentAccountMid => _api.IsLoggedIn ? _api.CurrentUser?.Mid ?? 0 : 0;

        private async Task RefreshHomeForAccountAsync()
        {
            if (_creatorVisible || _libraryVisible || _watching || _liveVisible || _feedNavigation.Section != HomeSection.Recommendations
                || _feedNavigation.IsSearch || _loadedFeedAccountMid == CurrentAccountMid) return;
            _feedNavigation.SelectSection(HomeSection.Recommendations);
            await LoadFeedAsync(true);
        }

        private async Task GoHomeAndRestoreFeedAsync()
        {
            GoHome();
            await RefreshHomeForAccountAsync();
        }

        private async Task RefreshFeedAsync()
        {
            // The live room list keeps its rooms between visits; LB+X must
            // reload them instead of only showing the cached page again.
            if (_liveVisible && !_feedNavigation.IsSearch) { await LiveHub.RefreshRoomsAsync(); return; }
            CaptureVisibleHomeFeedPosition();
            EnsureHomeFeedAccount();
            InvalidateHomeFeedSection();
            _feedNavigation.Refresh();
            await LoadFeedAsync(!_feedNavigation.IsSearch && _feedNavigation.Section == HomeSection.Recommendations);
        }

        private async void Media_Opened(MediaPlayer sender, object args)
        {
            var source = sender.Source;
            RecordFfmpegVideoState("ffmpeg-video-opened");
            ApplyFfmpegSurfaceCrop(sender);
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    if (_disposed || !_watching || source == null || source != _media.Source) return;
                    _sourceLoading = false;
                    RecordPlaybackTrack(_audioOnlyPlayback ? "background-audio-opened" : "media-opened", _playback,
                        " native=" + _media.PlaybackSession.NaturalVideoWidth + "x" + _media.PlaybackSession.NaturalVideoHeight);
                    _playbackHealth.Reset();
                    PlaybackError.Text = "";
                    ErrorPanel.Visibility = Visibility.Collapsed;
                    OfficialVideoButton.Visibility = Visibility.Collapsed;
                    ApplyRestorePosition();
                    ApplyVideoPicture();
                    ApplyPlaybackSpeed();
                    // MediaOpened can still report the placeholder display size.
                    // Standard 4K tracks already passed encoded-dimension checks.
                    if (!_audioOnlyPlayback && !await ValidateNativeFrameRateAsync()) return;
                    if (_disposed || !_watching || source != _media.Source) return;
                    if (_libraryVisible || _creatorVisible) _wantsPlayback = _resumeAfterOpen = false;
                    if (_resumeAfterOpen) _ = PlayWithDisplayAsync(); else _media.Pause();
                    UpdatePlaybackUi();
                    _playerUi.Touch(DateTimeOffset.UtcNow);
                    SetStatus(_playback?.QualityNotice ?? "");
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    if (!_disposed && _watching && source == _media.Source)
                    { _wantsPlayback = _resumeAfterOpen = false; _media.Pause(); SetStatus("播放初始化失败：" + Friendly(error)); UpdatePlaybackUi(); }
                }
            });
        }

        private async void Media_Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            var source = sender.Source;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                if (_disposed || !_watching || source == null || source != _media.Source) return;
                RecordPlaybackTrack("native-media-error", _playback,
                    " error=" + args.Error + " hresult=" + (args.ExtendedErrorCode?.HResult.ToString("X8") ?? "none")
                    + " " + (_adaptivePlayback?.TransportDiagnostic ?? "transport=mp4"));
                if (await TryRecoverFailedDownloadAsync(args.Error, source, args.ExtendedErrorCode?.HResult ?? 0)) return;
                if (NativePlaybackFallback(_playback) != null && _video != null)
                {
                    var fallback = NativePlaybackFallback(_playback);
                    _playback.QualityFailure = PlaybackQualityFailure.PlaybackFailed;
                    RecordPlaybackTrack("media-failed", _playback,
                        " error=" + args.Error + " hresult=" + (args.ExtendedErrorCode?.HResult.ToString("X8") ?? "none"));
                    bool audioFallback = ReferenceEquals(fallback, _playback.AudioFallback);
                    _playback.AudioFallback = _playback.CodecFallback = null;
                    fallback.QualityFailure = PlaybackQualityFailure.PlaybackFailed;
                    if (audioFallback) fallback.AudioNotice = EnhancedAudioFallbackNotice(_playback, false);
                    else if (fallback.UsesSdrToneMapping && _playback.IsHdr10 && !_playback.UsesSdrToneMapping)
                        fallback.QualityNotice = "HDR10 输出播放失败，正在用同一 HDR10 源以 SDR 色调映射播放。";
                    else fallback.QualityNotice = (args.Error == MediaPlayerError.NetworkError
                        ? "原线路下载失败且备用线路重试未能恢复" : "原轨道播放失败")
                        + "，正在尝试实际 " + fallback.Quality + " 的另一条兼容播放源。";
                    await LoadPartAsync(_currentCid, fallback.QualityId, true, fallback);
                    return;
                }
                _sourceLoading = _sessionBuffering = _wantsPlayback = false;
                if (_playback != null) _playback.QualityFailure = PlaybackQualityFailure.PlaybackFailed;
                RecordPlaybackTrack("media-failed", _playback,
                    " error=" + args.Error + " hresult=" + (args.ExtendedErrorCode?.HResult.ToString("X8") ?? "none"));
                _media.Pause();
                await ResetPlaybackDisplayAsync();
                if (_disposed || !_watching || source != _media.Source) return;
                PlaybackError.Text = "视频播放失败。播放地址可能已过期，或当前编码无法解码。\n请选择「重试」重新加载。";
                ErrorPanel.Visibility = Visibility.Visible;
                ShowControls();
                OfficialVideoButton.Visibility = Visibility.Visible;
                string nativeError = args.ExtendedErrorCode == null ? "" : " · 0x" + args.ExtendedErrorCode.HResult.ToString("X8");
                SetStatus("播放器错误：" + args.Error + nativeError);
                UpdatePlaybackUi();
            });
        }

        private void ShowPlaybackIndexError()
        {
            // Stop the native whole-file retry loop after compatibility fails.
            _resumeAfterOpen = false;
            StopMedia(false);
            PlaybackError.Text = "视频索引暂时无法解析，已停止重复下载。\n请选择「重试」重新获取播放地址，或手动选择其他画质。";
            ErrorPanel.Visibility = Visibility.Visible;
            ShowControls(); UpdatePlaybackUi();
            SetStatus("视频索引加载失败，请重试。");
        }

        private async void Media_Ended(MediaPlayer sender, object args)
        {
            var source = sender.Source;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    if (_disposed || !_watching || source == null || source != _media.Source) return;
                    if (_playbackIsPreview && _playingEpisodeItem != null)
                    {
                        // A paid episode's preview ended: never mark the film watched or advance.
                        var previewEnd = _media.PlaybackSession.Position;
                        _wantsPlayback = _resumeAfterOpen = false;
                        _sessionBuffering = false;
                        _media.Pause();
                        await FlushPlaybackHistoryAsync();
                        if (_disposed || !_watching || source != _media.Source) return;
                        await ResetPlaybackDisplayAsync();
                        if (_disposed || !_watching || source != _media.Source) return;
                        await ShowPreviewPaywallAsync(previewEnd);
                        return;
                    }
                    await FlushPlaybackHistoryAsync(true);
                    if (_disposed || !_watching || source != _media.Source) return;
                    NoteVideoFinished();
                    HideAutoNextNotice();
                    // B during the "即将播放下一条视频" notice keeps this video on screen.
                    if (!ReferenceEquals(_autoNextCancelledSource, source) && await AdvanceAfterEndAsync(source)) return;
                    _wantsPlayback = _resumeAfterOpen = false;
                    _sessionBuffering = false;
                    _media.Pause();
                    await ResetPlaybackDisplayAsync();
                    if (_disposed || !_watching || source != _media.Source) return;
                    UpdatePlaybackUi(); ShowControls(); SetStatus("播放结束，可选择其他分 P 或按 " + ControlHints.BackKey + " 返回");
                }
                catch (Exception ex) {
                    if (!_disposed && source == _media.Source) {
                        _wantsPlayback = _resumeAfterOpen = false; _media.Pause(); ResetPlaybackBuffering();
                        UpdatePlaybackUi(); ShowControls(); SetStatus("连续播放已停止：" + Friendly(ex));
                    }
                }
            });
        }

        private async void Playback_StateChanged(MediaPlaybackSession sender, object args)
        {
            var source = _media.Source;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_disposed || !_watching || source == null || source != _media.Source) return;
                UpdatePlaybackUi();
            });
        }
        private async void Playback_BufferingStarted(MediaPlaybackSession sender, object args)
        {
            var source = _media.Source;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_disposed || !_watching || source == null || source != _media.Source) return;
                _sessionBuffering = true;
                if (AppVersionInfo.IsTestBuild) RecordBufferingDiagnostic(sender, "BufferingStarted");
                UpdatePlaybackUi();
            });
        }
        private async void Playback_BufferingEnded(MediaPlaybackSession sender, object args)
        {
            var source = _media.Source;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_disposed || !_watching || source == null || source != _media.Source) return;
                _sessionBuffering = false;
                if (AppVersionInfo.IsTestBuild) RecordBufferingDiagnostic(sender, "BufferingEnded");
                _nextTransportSample = DateTimeOffset.MinValue;
                UpdatePlaybackUi();
            });
        }
        private void UpdatePlaybackUi()
        {
            if (_disposed) return;
            var session = _media.PlaybackSession;
            bool playing = _media.Source != null && _wantsPlayback && session.PlaybackState == MediaPlaybackState.Playing;
            bool opening = _sourceLoading || (_media.Source != null && session.PlaybackState == MediaPlaybackState.Opening);
            bool buffering = _wantsPlayback && (_sessionBuffering || session.PlaybackState == MediaPlaybackState.Buffering || IsWaitingForPlaybackBuffer
                || IsSplitTransportStarved(session.PlaybackState));
            _playbackHealth.Update(DateTimeOffset.UtcNow, session.Position, playing, opening, buffering);
            bool waiting = _watching && ErrorPanel.Visibility != Visibility.Visible && _playbackHealth.Waiting;
            PlayerBusy.IsActive = waiting;
            BufferingOverlay.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
            BufferingLabel.Text = opening ? "正在加载视频…" : "正在缓冲，请稍候…";
            UpdatePlaybackTransport(waiting, _playbackHealth.Stalled);
            if (AppVersionInfo.IsTestBuild) ObservePlaybackDiagnostics(session, playing, waiting);
            Danmaku.Update(session.Position, playing && !waiting, playing ? session.PlaybackRate : 1);
            DanmakuBurst.Update(session.Position, Danmaku.Visibility == Visibility.Visible);
            UpdateDanmakuMask(session.Position);
            string playGlyph = _wantsPlayback ? "\uE769" : "\uE768";
            if (PlayPauseIcon.Glyph != playGlyph)
            {
                PlayPauseIcon.Glyph = playGlyph;
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(PlayPauseButton, _wantsPlayback ? "暂停" : "播放");
            }
        }

        private async void Playback_NaturalVideoSizeChanged(MediaPlaybackSession sender, object args)
        {
            var source = _media.Source;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_disposed || !_watching || _audioOnlyPlayback || source == null || source != _media.Source) return;
                uint width = sender.NaturalVideoWidth, height = sender.NaturalVideoHeight;
                if (width == 0 || height == 0) return;
                RecordPlaybackTrack("media-size-changed", _playback,
                    " native=" + width + "x" + height + " state=" + sender.PlaybackState);
            });
        }

        private void Clock_Tick(object sender, object e)
        {
            UpdateSleepTimer();
            if (_inBackground) { try { ObservePlaybackHistory(); UpdatePlaybackTransport(_sourceLoading || _media.PlaybackSession.PlaybackState == MediaPlaybackState.Buffering); } catch (Exception ex) { RecordBackgroundFailure("clock", ex); } return; }
            RenderSubtitle();
            ObservePlaybackHistory();
            if (!_watching || _creatorVisible || _libraryVisible) return;
            UpdatePlaybackUi();
            if (_media.Source == null) return;
            ApplyRestorePosition();
            var session = _media.PlaybackSession;
            double duration = session.NaturalDuration.TotalSeconds;
            bool previewing = _seeking || SeekPreviewActive;
            if (!previewing)
            {
                _updatingSlider = true;
                SeekSlider.Maximum = Math.Max(1, duration);
                SeekSlider.Value = Math.Min(SeekSlider.Maximum, session.Position.TotalSeconds);
                _updatingSlider = false;
            }
            bool playing = session.PlaybackState == MediaPlaybackState.Playing;
            TimeLabel.Text = (previewing ? MediaTimeFormatter.Format(SeekSlider.Value) : FormatTime(session.Position)) + " / " + FormatTime(session.NaturalDuration);
            UpdateAutoNextNotice(session, duration, playing && !previewing);
            RecordSeasonProgress(session, duration, playing && !previewing);
            if (_playerUi.CanAutoHide(DateTimeOffset.UtcNow, playing, _adjustingVolume || _dialogOpen || _inputPaneVisible || previewing || PlayerBusy.IsActive || ErrorPanel.Visibility == Visibility.Visible)) HideControls();
        }

        private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_updatingSlider && _media.Source != null && _media.PlaybackSession.CanSeek)
            {
                ClearSeekPreview();
                SeekToPosition(TimeSpan.FromSeconds(e.NewValue));
                TimeLabel.Text = MediaTimeFormatter.Format(e.NewValue) + " / " + FormatTime(_media.PlaybackSession.NaturalDuration);
            }
        }
        private IReadOnlyList<PlaybackBufferRange> _seekBufferFractions = Array.Empty<PlaybackBufferRange>();
        private readonly Brush _seekBufferBrush = AppTheme.Fixed(255, 146, 164, 183);

        private void SetSeekBufferRanges(IEnumerable<PlaybackBufferRange> ranges, double duration)
        {
            _seekBufferFractions = PlaybackBufferRanges.TimelineFractions(duration, ranges);
            DrawSeekBufferTrack();
        }

        private void SeekBufferTrack_SizeChanged(object sender, SizeChangedEventArgs e) => DrawSeekBufferTrack();

        private void DrawSeekBufferTrack()
        {
            double width = SeekBufferTrack.ActualWidth;
            var segments = SeekBufferTrack.Children;
            int count = width > 0 ? _seekBufferFractions.Count : 0;
            while (segments.Count > count) segments.RemoveAt(segments.Count - 1);
            for (int i = 0; i < count; ++i)
            {
                if (i == segments.Count) segments.Add(new Border { Height = 2, Background = _seekBufferBrush });
                var segment = (Border)segments[i];
                var range = _seekBufferFractions[i];
                Canvas.SetLeft(segment, width * range.Start);
                segment.Width = width * (range.End - range.Start);
            }
        }
        private void Seek_Pressed(object sender, PointerRoutedEventArgs e) { _seeking = true; _playerUi.Touch(DateTimeOffset.UtcNow); }
        private void Seek_Released(object sender, PointerRoutedEventArgs e) { _seeking = false; _playerUi.Touch(DateTimeOffset.UtcNow); }
        private async void PlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            if (_media.Source == null) return;
            _wantsPlayback = !_wantsPlayback;
            _resumeAfterOpen = _wantsPlayback;
            if (_wantsPlayback) await PlayWithDisplayAsync();
            else { CancelDisplayPlayRequest(); _media.Pause(); }
            if (_disposed) return;
            _playbackHealth.Reset(); UpdatePlaybackUi();
            ShowControls();
        }
        private void DanmakuToggle_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) { DanmakuToggle.IsChecked = Danmaku.Visibility == Visibility.Visible; return; }
            bool enabled = DanmakuToggle.IsChecked == true;
            ApplyDanmakuEnabled(enabled);
            try { _danmakuSettingsStore.SaveEnabled(enabled); }
            catch (Exception ex) { SetStatus("弹幕开关已生效，但保存失败：" + Friendly(ex)); }
        }
        private void ShowControls(bool focus = false)
        {
            bool changed = !_playerUi.ControlsVisible;
            _playerUi.Show(DateTimeOffset.UtcNow);
            if (changed) ApplyPlayerUi();
            if (focus && _playerUi.Drawer == PlayerDrawer.None) PlayPauseButton.Focus(FocusState.Programmatic);
        }
        private void HideControls()
        {
            if (!_playerUi.ControlsVisible || _playerUi.Drawer != PlayerDrawer.None) return;
            _playerInput.UsePlayback();
            _playerUi.Hide(); ApplyPlayerUi(); PlayerSurface.Focus(FocusState.Programmatic);
            HidePointerWithControls();
        }
        private void DisablePointerCursor()
        {
            // Application.RequiresPointerMode is configured once in App's
            // constructor. Never write it from page loading, polling or resume:
            // the Xbox runtime can reject late application configuration.
            if (_pointerMode) return;
            RequiresPointer = RequiresPointer.Never;
            var frame = Window.Current.Content as Frame;
            if (frame != null) frame.RequiresPointer = RequiresPointer.Never;
            Window.Current.CoreWindow.PointerCursor = null;
        }
        private void RestoreNavigationFocus()
        {
            if (_disposed || _dialogOpen || _inputPaneVisible) return;
            DisablePointerCursor();
            if (_liveVisible) { LiveHub.RestoreFocus(); return; }
            if (_libraryVisible) { AccountLibrary.RestoreFocus(); return; }
            if (_creatorVisible) { CreatorHub.RestoreFocus(); return; }
            if (!_watching) { RestoreHomeGamepadFocus(); return; }
            if (_playerUi.Drawer == PlayerDrawer.Comments)
            {
                if (_viewingReplies) RepliesBackButton.Focus(FocusState.Keyboard);
                else CommentsCloseButton.Focus(FocusState.Keyboard);
            }
            else if (_playerUi.Drawer == PlayerDrawer.Settings) SettingsCloseButton.Focus(FocusState.Keyboard);
            else if (_playerUi.Drawer == PlayerDrawer.DanmakuSettings) DanmakuSettingsCloseButton.Focus(FocusState.Keyboard);
            else if (_playerUi.Drawer == PlayerDrawer.Interactions) InteractionSide.RestoreFocus();
            else if (_playerUi.ControlsVisible)
            {
                if (_playerInput.Mode != PlayerInputMode.Controls) _playerInput.SelectButton(0, PlayerButtons.Length);
                FocusPlayerInput();
            }
            else PlayerSurface.Focus(FocusState.Programmatic);
        }
        private void ApplyPlayerUi()
        {
            UpdateVolumeLabel();
            PlaybackChrome.Visibility = _playerUi.ControlsVisible ? Visibility.Visible : Visibility.Collapsed;
            UpdatePlayerInputHint();
            SettingsSide.Visibility = _playerUi.Drawer == PlayerDrawer.Settings ? Visibility.Visible : Visibility.Collapsed;
            DanmakuSettingsSide.Visibility = _playerUi.Drawer == PlayerDrawer.DanmakuSettings ? Visibility.Visible : Visibility.Collapsed;
            CommentSide.Visibility = _playerUi.Drawer == PlayerDrawer.Comments && !_viewingReplies ? Visibility.Visible : Visibility.Collapsed;
            ReplySide.Visibility = _playerUi.Drawer == PlayerDrawer.Comments && _viewingReplies ? Visibility.Visible : Visibility.Collapsed;
            InteractionSide.Visibility = _playerUi.Drawer == PlayerDrawer.Interactions ? Visibility.Visible : Visibility.Collapsed;
            if (_playerUi.Drawer != PlayerDrawer.Interactions) InteractionSide.StopRequests();
            DrawerBackdrop.Visibility = _playerUi.Drawer == PlayerDrawer.None ? Visibility.Collapsed : Visibility.Visible;
            // A drawer owns focus; prevent invisible/covered controls from intercepting the D-pad.
            PlaybackChrome.IsHitTestVisible = _playerUi.Drawer == PlayerDrawer.None;
            PlaybackChrome.IsEnabled = _playerUi.Drawer == PlayerDrawer.None;
            PlayerSurface.IsEnabled = _playerUi.Drawer == PlayerDrawer.None;
            ApplyCommentLayout();
            if (_pausedRecommendationsVisible) {
                PlaybackChrome.Visibility = Visibility.Collapsed;
                PlayerSurface.IsEnabled = false;
            }
            UpdateGamepadFocusOutline();
        }
        private void CloseDrawer()
        {
            _commentActionCard = null; _commentActionReturn = null;
            var drawer = _playerUi.Drawer;
            if (drawer == PlayerDrawer.Settings) Cancel(ref _qualityCts);
            Cancel(ref _replyCts); _viewingReplies = _loadingReplies = false;
            RepliesBusy.IsActive = false;
            _playerUi.Close(DateTimeOffset.UtcNow);
            ApplyPlayerUi();
            if (_playerInput.Mode == PlayerInputMode.Controls)
            {
                var target = drawer == PlayerDrawer.Settings ? (_settingsShowsOptions ? PlaybackOptionsButton : QualityButton) : drawer == PlayerDrawer.DanmakuSettings ? DanmakuSettingsButton
                    : drawer == PlayerDrawer.Interactions ? InteractionButton : CommentsButton;
                _playerInput.SelectButton(Array.IndexOf(PlayerButtons, target), PlayerButtons.Length);
                FocusPlayerInput();
            }
            else PlayerSurface.Focus(FocusState.Programmatic);
        }
        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            DisablePointerCursor();
            ShowSettingsSection(false);
            _playerUi.Open(PlayerDrawer.Settings, DateTimeOffset.UtcNow); ApplyPlayerUi();
            if (AppVersionInfo.IsTestBuild)
            {
                PlaybackSettingsScroll.ChangeView(null, 0, null, true);
                RefreshPlaybackDiagnosticPanel(_media.PlaybackSession, _gamepadClock.Elapsed);
            }
            SettingsCloseButton.Focus(FocusState.Programmatic);
        }
        // 播放设置 (gear): loop, background playback and playback status share
        // the settings drawer; 画质 shows only quality and audio tracks.
        private bool _settingsShowsOptions;
        private void ShowSettingsSection(bool options)
        {
            _settingsShowsOptions = options;
            SettingsTitle.Text = options ? "播放设置" : "画质";
            QualitySection.Visibility = options ? Visibility.Collapsed : Visibility.Visible;
            PlaybackOptionsSection.Visibility = options ? Visibility.Visible : Visibility.Collapsed;
        }
        private void PlaybackOptions_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            DisablePointerCursor();
            ShowSettingsSection(true);
            _playerUi.Open(PlayerDrawer.Settings, DateTimeOffset.UtcNow); ApplyPlayerUi();
            PlaybackSettingsScroll.ChangeView(null, 0, null, true);
            SettingsCloseButton.Focus(FocusState.Programmatic);
        }
        private async void Comments_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            _viewingReplies = false;
            DisablePointerCursor();
            _playerUi.Open(PlayerDrawer.Comments, DateTimeOffset.UtcNow); ApplyPlayerUi();
            CommentsCloseButton.Focus(FocusState.Programmatic);
            if (!_loadingComments && (_lastCommentResult == null || _commentsLoadFailed)) await LoadCommentsAsync(true);
        }
        private void DrawerClose_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) CloseDrawer(); }
        private void DrawerBackdrop_Tapped(object sender, TappedRoutedEventArgs e) { if (!IgnorePlayerClick()) CloseDrawer(); e.Handled = true; }
        private void HideControls_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) HideControls(); }
        private void PlayerSurface_Click(object sender, RoutedEventArgs e) => PlayPause_Click(sender, e);
        private void Home_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (ScreenSaverConsumesInput()) { args.Handled = true; return; }
            if (OwnsTvPanelNavigation)
            {
                args.Handled = GamepadKeyRouting.IsNavigationEvent(args) || PlayerConfirmKey(args.Key)
                    || PlayerDirectionKey(args.Key, out _) || args.Key == VirtualKey.Tab;
                return;
            }
            if ((_watching && !_creatorVisible) || _dialogOpen || _inputPaneVisible || IsNativeGamepadEditorActive) return;
            if (IsAuxiliaryGamepadEvent(args)) { args.Handled = true; return; }
            if (HandleBrowseKeyboard(args)) { args.Handled = true; return; }
            if (_liveVisible && !GamepadKeyRouting.IsNavigationEvent(args) &&
                (args.Key == VirtualKey.Up || args.Key == VirtualKey.Down || args.Key == VirtualKey.Left || args.Key == VirtualKey.Right
                    || args.Key == VirtualKey.Enter || args.Key == VirtualKey.Space))
            {
                args.Handled = DispatchLiveSectionKey(args.Key, args.KeyStatus.WasKeyDown);
                return;
            }
            // CoreWindow owns virtual navigation; physical pads use the sampler.
            // Neither path should also execute a native GridView action.
            if (GamepadKeyRouting.IsNavigationEvent(args)) args.Handled = true;
        }

        private void Home_PreviewKeyUp(object sender, KeyRoutedEventArgs args)
        {
            if (OwnsTvPanelNavigation)
            {
                args.Handled = GamepadKeyRouting.IsNavigationEvent(args) || PlayerConfirmKey(args.Key)
                    || PlayerDirectionKey(args.Key, out _) || args.Key == VirtualKey.Tab;
                return;
            }
            if ((_watching && !_creatorVisible) || _dialogOpen || _inputPaneVisible || IsNativeGamepadEditorActive) return;
            if (GamepadKeyRouting.IsNavigationEvent(args)) args.Handled = true;
        }

        private void Watch_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (_dialogOpen || _inputPaneVisible || IsNativeGamepadEditorActive) return;
            if (IsAuxiliaryGamepadEvent(args)) { args.Handled = true; return; }
            if (GamepadKeyRouting.IsNavigationEvent(args)) { args.Handled = true; return; }
            if (PlayerConfirmKey(args.Key) && _playerInput.ConfirmHeld) { args.Handled = true; return; }
            // Tunnel before Button/ToggleButton can turn A into a native Click.
            if (HandlePlayerKeyboard(args)) { args.Handled = true; return; }
            if (HandlePlayerKey(args.Key, args.KeyStatus.WasKeyDown)) args.Handled = true;
        }

        private void Watch_PreviewKeyUp(object sender, KeyRoutedEventArgs args)
        {
            if (_dialogOpen || _inputPaneVisible || IsNativeGamepadEditorActive) return;
            if (HandleDesktopPlayerKeyUp(args)) { args.Handled = true; return; }
            if (GamepadKeyRouting.IsNavigationEvent(args)) { args.Handled = true; return; }
            if (!PlayerConfirmKey(args.Key)) return;
            bool handled = _playerInput.ConfirmHeld;
            _playerInput.ConfirmKeyUp(DateTimeOffset.UtcNow);
            if (handled) args.Handled = true;
        }

        private Control[] PlayerHeaderButtons => new Control[] { WatchBackButton, VideoOwnerButton, WatchCacheButton, WatchSearchButton, WatchAccountButton };

        // 互动 moved into the pull-down panel's 简介 page; offline playback has
        // no comments (no network), so 评论 leaves the row as well.
        private bool IsOfflinePlayback => !string.IsNullOrEmpty(_playback?.OfflineEntryId);
        private Control[] PlayerButtons => IsOfflinePlayback
            ? new Control[] { PlayPauseButton, VolumeButton, PlaybackSpeedButton, DanmakuToggle, DanmakuSettingsButton,
                QualityButton, SubtitleButton, PlaybackOptionsButton, HidePlayerControlsButton }
            : new Control[] { PlayPauseButton, VolumeButton, PlaybackSpeedButton,
            DanmakuToggle, DanmakuEntryButton, DanmakuSettingsButton,
            CommentsButton, QualityButton, SubtitleButton, PlaybackOptionsButton, HidePlayerControlsButton };

        private bool IgnorePlayerClick() => !_dispatchingPlayerAction
            && (!_playerInput.AcceptClick(DateTimeOffset.UtcNow) || _rawGamepadInput.SuppressesClick(_gamepadClock.Elapsed));

        private void UpdatePlayerInputHint()
        {
            // Once the chrome hides, the surface is the only player control left
            // to hold focus, and UWP ignores Focus() on an IsTabStop=false
            // control. Keep it a tab stop while hidden, otherwise focus dies
            // with the collapsed button and WatchView stops seeing routed keys.
            PlayerSurface.IsTabStop = !_playerUi.ControlsVisible;
            PlayerInputHint.Text = ControlHints.Mode == ControlInputMode.Gamepad
                ? (_playerInput.Mode == PlayerInputMode.Playback
                    ? ControlHints.PlayerHintGamepadPlayback
                    : ControlHints.PlayerHintGamepadNavigate)
                : ControlHints.PlayerHintKeyboard;
        }

        // Prompts on long-lived controls are refreshed in place when the active
        // input device changes; panels created later read the new mode directly.
        private void ControlHints_ModeChanged()
        {
            if (_disposed) return;
            if (!Dispatcher.HasThreadAccess)
            {
                var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, ControlHints_ModeChanged);
                return;
            }
            ApplyStaticHints();
            UpdatePlayerInputHint();
            AccountLibrary.RefreshHint();
            CreatorHub.RefreshHint();
            InteractionSide.RefreshHint();
            LiveHub.RefreshHint();
        }

        private void FocusPlayerInput()
        {
            UpdatePlayerInputHint();
            DisablePointerCursor();
            if (_playerInput.Row == PlayerFocusRow.Seek) SeekSlider.Focus(FocusState.Keyboard);
            else if (_playerInput.Row == PlayerFocusRow.Header) PlayerHeaderButtons[_playerInput.HeaderIndex].Focus(FocusState.Keyboard);
            else
            {
                var buttons = PlayerButtons;
                _playerInput.SelectButton(Math.Min(_playerInput.ButtonIndex, buttons.Length - 1), buttons.Length);
                buttons[_playerInput.ButtonIndex].Focus(FocusState.Keyboard);
            }
            UpdateGamepadFocusOutline();
        }

        private static bool PlayerDirectionKey(VirtualKey key, out PlayerDirection direction)
        {
            direction = PlayerDirection.Left;
            switch (key)
            {
                case VirtualKey.Left: case VirtualKey.GamepadDPadLeft: case VirtualKey.GamepadLeftThumbstickLeft: case VirtualKey.NavigationLeft: return true;
                case VirtualKey.Right: case VirtualKey.GamepadDPadRight: case VirtualKey.GamepadLeftThumbstickRight: case VirtualKey.NavigationRight: direction = PlayerDirection.Right; return true;
                case VirtualKey.Up: case VirtualKey.GamepadDPadUp: case VirtualKey.GamepadLeftThumbstickUp: case VirtualKey.NavigationUp: direction = PlayerDirection.Up; return true;
                case VirtualKey.Down: case VirtualKey.GamepadDPadDown: case VirtualKey.GamepadLeftThumbstickDown: case VirtualKey.NavigationDown: direction = PlayerDirection.Down; return true;
                default: return false;
            }
        }

        private static bool PlayerConfirmKey(VirtualKey key) => key == VirtualKey.GamepadA || key == VirtualKey.NavigationAccept || key == VirtualKey.Enter || key == VirtualKey.Space;

        private bool HandlePlayerKey(VirtualKey key, bool repeat)
        {
            if (!_watching || _libraryVisible || _dialogOpen || _inputPaneVisible || _playerUi.Drawer != PlayerDrawer.None) return false;
            if (_pausedRecommendationsVisible) return HandlePausedRecommendationKey(key, repeat);
            if (TryRemoteSeek(key)) return true;
            var now = DateTimeOffset.UtcNow;
            PlayerDirection direction;
            if (PlayerDirectionKey(key, out direction))
            {
                if (direction == PlayerDirection.Down && !_adjustingVolume && CanOpenPausedRecommendations
                    && (_playerInput.Mode == PlayerInputMode.Playback || _playerInput.Row == PlayerFocusRow.Buttons))
                { _ = OpenPausedRecommendationsAsync(); return true; }
                if (_adjustingVolume)
                { if (direction == PlayerDirection.Left || direction == PlayerDirection.Right)
                    VolumeSlider.Value = Math.Max(0, Math.Min(100, VolumeSlider.Value + (direction == PlayerDirection.Left ? -5 : 5))); return true; }
                _adjustingVolume = false;
                ShowControls();
                var navigation = _playerInput.Navigate(direction, PlayerButtons.Length, PlayerHeaderButtons.Length);
                _playerUi.Touch(now);
                if (navigation.SeekSeconds != 0) Skip(navigation.SeekSeconds);
                FocusPlayerInput();
                return true;
            }
            if (!PlayerConfirmKey(key)) return false;
            if (!_playerInput.ConfirmKeyDown(now, repeat)) return true;
            _playerUi.Touch(now);
            _dispatchingPlayerAction = true;
            try
            {
                if (_playerInput.Mode == PlayerInputMode.Controls)
                {
                    if (_playerInput.Row == PlayerFocusRow.Seek)
                    { _playerInput.SelectButton(_playerInput.ButtonIndex, PlayerButtons.Length); FocusPlayerInput(); }
                    else if (_playerInput.Row == PlayerFocusRow.Header) ActivatePlayerButton(PlayerHeaderButtons[_playerInput.HeaderIndex]);
                    else ActivatePlayerButton(PlayerButtons.ElementAtOrDefault(_playerInput.ButtonIndex));
                }
                else
                {
                    PlayPause_Click(PlayPauseButton, new RoutedEventArgs());
                    _playerInput.SelectButton(0, PlayerButtons.Length);
                    FocusPlayerInput();
                }
            }
            finally { _dispatchingPlayerAction = false; }
            return true;
        }

        private void ActivatePlayerButton(Control button)
        {
            var args = new RoutedEventArgs();
            if (button == PlayPauseButton || button == PlayerSurface) PlayPause_Click(button, args);
            else if (button == DanmakuToggle) { DanmakuToggle.IsChecked = DanmakuToggle.IsChecked != true; DanmakuToggle_Click(button, args); }
            else if (button == DanmakuEntryButton) DanmakuEntry_Click(button, args);
            else if (button == CommentsButton) Comments_Click(button, args);
            else if (button == InteractionButton) Interactions_Click(button, args);
            else if (button == DanmakuSettingsButton) DanmakuSettings_Click(button, args);
            else if (button == QualityButton) Settings_Click(button, args);
            else if (button == SubtitleButton) Subtitle_Click(button, args);
            else if (button == VolumeButton) VolumeSelect_Click(button, args);
            else if (button == PlaybackSpeedButton) PlaybackSpeed_Click(button, args);
            else if (button == PlaybackOptionsButton) PlaybackOptions_Click(button, args);
            else if (button == ErrorRetryButton) RetryPlayback_Click(button, args);
            else if (button == HidePlayerControlsButton) HideControls();
            else if (button == WatchBackButton) BackToFeed_Click(button, args);
            else if (button == VideoOwnerButton) VideoCreator_Click(button, args);
            else if (button == WatchCacheButton) WatchCache_Click(button, args);
            else if (button == WatchSearchButton) SearchFocus_Click(button, args);
            else if (button == WatchAccountButton) Account_Click(button, args);
            else if (button == OfficialVideoButton) OfficialVideo_Click(button, args);
        }
        private void UpdateQualities()
        {
            CommentsButton.Visibility = DanmakuEntryButton.Visibility = IsOfflinePlayback ? Visibility.Collapsed : Visibility.Visible;
            var previousQuality = (FocusManager.GetFocusedElement() as Button)?.Tag as int?;
            QualityOptions.Children.Clear();
            if (_playback == null) return;
            QualityButton.Content = _playback.Quality;
            string membership = !_api.IsLoggedIn ? "未登录" : _api.CurrentUser?.IsPremium == true ? "大会员已识别" : "已登录，未识别大会员";
            string dimensions = _playback.VideoWidth > 0 && _playback.VideoHeight > 0
                ? " · " + _playback.VideoWidth + "×" + _playback.VideoHeight : "";
            string codec = _playback.VideoCodec ?? "";
            string codecName = codec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ? "H.264"
                : codec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase) ? "HEVC"
                : codec.StartsWith("av01", StringComparison.OrdinalIgnoreCase) ? "AV1" : "";
            var notice = string.IsNullOrWhiteSpace(_qualityRequestNotice) ? _playback.QualityNotice : _qualityRequestNotice;
            bool dolbyWithoutHdr10 = _playback.AvailableQualities.Any(item => item.Id == 126 && item.IsVisible && item.IsAvailable)
                && !_playback.AvailableQualities.Any(item => item.Id == 125);
            QualityHint.Text = "当前：" + _playback.Quality + dimensions + (codecName.Length > 0 ? " · " + codecName : "")
                + "\n" + membership
                + (_playback.VideoFrameRateNative > 0 ? " · " + _playback.VideoFrameRateNative.ToString("0.##") + " 帧/秒（系统解析）"
                    : _playback.VideoFrameRate > 0 ? " · " + _playback.VideoFrameRate.ToString("0.##")
                        + (_playback.RequiresNativeFrameRateValidation ? " 帧/秒（接口元数据，待验证）" : " 帧/秒（接口元数据）") : "")
                + (_playback.VideoBitrate > 0 ? " · " + (_playback.VideoBitrate / 1000000.0).ToString("0.##") + " Mbps" : "")
                + (_playback.HardwareHevcVerified ? _playback.RequiresNativeFrameRateValidation && !_playback.NativeFrameRateVerified
                    ? "\n已通过此分辨率的 60fps 基准 HEVC 查询；接口高帧率能力待确认" : "\n已通过此分辨率的硬件 HEVC 能力查询" : "")
                + (_playback.FourKDisplayVerified ? "\n已通过独立的 4K 显示能力查询" : "")
                + (_playback.AllowsScaledSdrOutput && _playbackDisplay?.Diagnostic == "action=default-sdr-downscale"
                    ? DeviceLabel.ScaledSdrNotice : "")
                + (_ffmpegVideo != null && !_playback.DolbyVisionHlgFfmpeg ? "\n视频解码：FFmpeg 硬解（D3D11）" : "")
                + (_playback.DolbyVisionBaseLayer ? (_playback.DolbyVisionRpuForward ? DolbyVisionRpuNotice(_playback) : _playback.DolbyVisionDisplayOnly ? "\n视频源：杜比视界 Profile 8.4（HLG 基础层，HDMI 杜比视界模式，未使用动态元数据）" : _playback.DolbyVisionHlgFfmpeg ? "\n视频源：杜比视界 Profile 8.4 · HLG 基础层经 FFmpeg 硬解以 HDR 播放" : _playback.IsHdr10 ? "\n视频源：杜比视界 Profile 8.1 · 以 HDR10 基础层播放" : "\n视频源：杜比视界 Profile 8.4 · HLG 基础层按 SDR 兼容画面播放")
                    : _playback.IsHdr10 ? "\n视频源：HDR10" +(_playback.UsesSdrToneMapping ? " → SDR（系统色调映射）" : "") : "")
                + (_playback.IsDolbyVision ? (_playback.DolbyVisionProfile8Output > 0 ? "\n视频源：杜比视界 Profile " + (_playback.DolbyVisionHlgTransferPatch ? "8.4（HLG 基础层，传输特性 " + BilibiliClient.DolbyVisionHlgTransferTarget + "）" : "8.1") + " · 实验性杜比视界输出" : "\n视频源：杜比视界 Profile 5（实验性）") : "")
                + (dolbyWithoutHdr10 && !_playback.IsDolbyVision ? "\n此视频提供杜比视界（实验性），可在下方画质列表选择。" : "")
                + (_playbackDisplay?.IsXbox == true && _playbackDisplay.Hdr10Active ? " · HDMI HDR10 输出已启用" : "")
                + (_playbackDisplay?.IsXbox == true && _playbackDisplay.DolbyVisionActive ? " · HDMI 杜比视界输出已启用" : "")
                + (_playbackDisplay?.IsXbox == true && _playbackDisplay.FourKActive
                    ? _playback.UsesSdrToneMapping ? "\nHDMI 4K SDR 输出已启用" : "\nHDMI 4K 输出已启用" : "")
                + (string.IsNullOrWhiteSpace(_playback.CapabilityDiagnostic) ? "" : "\n" + _playback.CapabilityDiagnostic)
                + (string.IsNullOrWhiteSpace(_playback.FrameRateNotice) ? "" : "\n" + _playback.FrameRateNotice)
                + (string.IsNullOrWhiteSpace(notice) ? "" : "\n" + notice);
            // Store builds show only user-facing notices; the capability and
            // codec details above are for developers (test builds).
            if (!AppVersionInfo.IsTestBuild) QualityHint.Text = string.IsNullOrWhiteSpace(notice) ? "" : notice;
            foreach (var quality in _playback.AvailableQualities.Where(item => item.IsVisible))
            {
                string entitlement = PlaybackQualityEntitlement.Badge(quality, _api.IsLoggedIn, _api.CurrentUser?.IsPremium == true);
                bool compatibilityTrial = quality.RequiresCompatibilityTrial
                    && !(quality.Id == _playback.QualityId && _playback.NativeFrameRateVerified);
                string badge = entitlement.Length > 0 ? entitlement : compatibilityTrial ? "兼容试播" : "";
                var button = new Button
                {
                    Style = (Style)Application.Current.Resources["TvRowButtonStyle"],
                    Tag = quality.Id, IsEnabled = quality.IsAvailable && entitlement.Length == 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    FontSize = 18, Padding = new Thickness(16, 12, 16, 12)
                };
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new TextBlock { Text = (_playback.QualityId == quality.Id ? "✓  " : "") + quality.Label
                    + (!quality.IsAvailable && !string.IsNullOrWhiteSpace(quality.Reason) && (quality.Id == 125 || entitlement.Length == 0)
                        ? " · " + quality.Reason : quality.IsProbe && entitlement.Length == 0 ? " · 点击获取" : ""),
                    TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                label.Foreground = button.Foreground;
                row.Children.Add(label);
                var requirement = new TextBlock { Text = badge, FontSize = 13, Opacity = .72,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                requirement.Foreground = button.Foreground;
                button.GotFocus += (focused, focusArgs) =>
                {
                    var brush = (Brush)AppTheme.Resource("TvFocusForegroundBrush");
                    label.Foreground = requirement.Foreground = brush;
                };
                button.LostFocus += (unfocused, focusArgs) => label.Foreground = requirement.Foreground = button.Foreground;
                Grid.SetColumn(requirement, 1); row.Children.Add(requirement); button.Content = row;
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, label.Text + (badge.Length > 0 ? "，" + badge : ""));
                button.Click += Quality_Click;
                QualityOptions.Children.Add(button);
            }
            if (previousQuality.HasValue && _playerUi.Drawer == PlayerDrawer.Settings && _playerInput.Mode == PlayerInputMode.Controls)
            {
                var available = QualityOptions.Children.OfType<Button>().Where(button => button.IsEnabled).ToList();
                var target = available.FirstOrDefault(button => (int)button.Tag == previousQuality.Value)
                    ?? available.FirstOrDefault(button => (int)button.Tag == _playback.QualityId) ?? available.FirstOrDefault();
                if (target == null || !target.Focus(FocusState.Keyboard)) SettingsCloseButton.Focus(FocusState.Keyboard);
            }
            UpdateVideoCodecOptions();
            UpdateAudioOptions();
            UpdateGamepadFocusOutline();
        }
        private async Task RefreshPlaybackQualitiesAsync()
        {
            if (!_watching || _video == null || _playback == null || _watchCts == null) return;
            var current = _playback;
            int generation = _partGeneration;
            var token = _watchCts.Token;
            var video = new VideoDetail { Bvid = _video.Bvid, Aid = _video.Aid, Cid = _currentCid };
            try
            {
                var latest = await GetCurrentPlaybackAsync(video, current.QualityId, token);
                if (token.IsCancellationRequested || generation != _partGeneration || _playback != current) return;
                // Refresh permissions without replacing the playing stream or its actual resolution.
                MergePlaybackQualities(current, latest);
                UpdateQualities();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) SetStatus("画质列表刷新失败，可选择「重试」：" + Friendly(ex)); }
        }
        private async void Quality_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            await SelectQualityAsync(Convert.ToInt32(((Button)sender).Tag, System.Globalization.CultureInfo.InvariantCulture));
        }

        private async Task SelectQualityAsync(int quality)
        {
            if (_video == null || _watchCts == null) return;
            var option = _playback?.AvailableQualities.FirstOrDefault(item => item.Id == quality);
            bool castGranted = _api.HasCastGrantFor(_currentCid, _playingEpisodeItem?.EpisodeId ?? 0);
            if (option == null || !option.IsAvailable || (!castGranted && PlaybackQualityEntitlement.Badge(option, _api.IsLoggedIn,
                _api.CurrentUser?.IsPremium == true).Length > 0)) return;
            // Dolby Vision applies to this video only and never becomes the
            // default quality for later videos.
            if (quality != DolbyVisionQuality)
                Windows.Storage.ApplicationData.Current.LocalSettings.Values["preferredVideoQuality"] = quality;
            else if (_preferredQuality != DolbyVisionQuality) _qualityBeforeDolbyVision = _preferredQuality;
            _preferredQuality = quality;
            if (_playback != null && quality == _playback.QualityId)
            {
                if (_playerUi.Drawer == PlayerDrawer.Settings) CloseDrawer();
                return;
            }
            Cancel(ref _qualityCts);
            var owner = _qualityCts = CancellationTokenSource.CreateLinkedTokenSource(_watchCts.Token);
            var token = owner.Token;
            var current = _playback;
            var video = new VideoDetail { Bvid = _video.Bvid, Aid = _video.Aid, Cid = _currentCid };
            int generation = _partGeneration;
            string target = current?.AvailableQualities.FirstOrDefault(item => item.Id == quality)?.Label ?? "所选画质";
            QualityHint.Text = "正在请求 " + target + "，当前视频继续播放…";
            SetBusy(true);
            try
            {
                var received = await GetCurrentPlaybackAsync(video, quality, token);
                token.ThrowIfCancellationRequested();
                if (_qualityCts != owner || _video?.Aid != video.Aid || _currentCid != video.Cid || _partGeneration != generation) return;
                if (received.QualityId != quality && current != null && _media.Source != null)
                {
                    MergePlaybackQualities(current, received);
                    _qualityRequestNotice = "已请求 " + target + "，B站本次返回 " + received.Quality + "。继续播放当前 " + current.Quality + "。";
                    UpdateQualities(); SetStatus(_qualityRequestNotice);
                    return;
                }
                if (_playerUi.Drawer == PlayerDrawer.Settings) CloseDrawer();
                await LoadPartAsync(video.Cid, quality, true, received);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (_qualityCts == owner && !token.IsCancellationRequested)
                {
                    _qualityRequestNotice = "画质请求失败：" + Friendly(ex) + "。当前播放保持不变。";
                    UpdateQualities(); SetStatus(_qualityRequestNotice);
                }
            }
            finally { if (_qualityCts == owner) Cancel(ref _qualityCts); SetBusy(false); }
        }

        private void GoHome(bool loadLive = true)
        {
            // Leaving the player ends any phone-account cast grant.
            _api.CastGrant = null;
            HideLiveSection();
            Cancel(ref _qualityCts);
            ++_textInputRequest;
            DisablePointerCursor();
            _playerUi.Reset(DateTimeOffset.UtcNow);
            _adjustingVolume = false;
            _playerInput.Reset();
            Cancel(ref _replyCts);
            _viewingReplies = _loadingReplies = false;
            ApplyPlayerUi();
            Header.Visibility = Footer.Visibility = Visibility.Visible;
            Root.Padding = HomePadding;
            _watching = false;
            _playingEpisodeItem = null;
            ++_partGeneration;
            Cancel(ref _watchCts);
            Cancel(ref _partCts);
            StopMedia();
            HomeView.Visibility = Visibility.Visible;
            WatchView.Visibility = Visibility.Collapsed;
            UpdateSectionButtons();
            // The section on screen was hidden in 外观与导航栏 meanwhile.
            if (loadLive && !_feedNavigation.IsSearch && !IsSectionTabVisible(_feedNavigation.Section))
            { _ = SelectSectionAsync(_feedNavigation.Home); return; }
            if (_feedNavigation.Section == HomeSection.Live && !_feedNavigation.IsSearch)
            { ShowLiveSectionSurface(); if (loadLive) _ = LoadLiveSectionAsync(); return; }
            if (!RestoreVisibleHomeFeedPosition())
            {
                if (!HomeResultGrid.Focus(FocusState.Programmatic)) HomeButton.Focus(FocusState.Programmatic);
                RestoreHomeGamepadFocus();
            }
        }
        private async Task ShowRecommendationsAsync()
        {
            if (_disposed) return;
            await SelectSectionAsync(_feedNavigation.Home);
        }
        private void RecordPlaybackTrack(string phase, PlaybackInfo playback, string detail = "")
        {
            if (playback == null) return;
            string codec = Regex.Replace(playback.VideoCodec ?? "", "[^A-Za-z0-9._-]", "");
            if (codec.Length > 80) codec = codec.Substring(0, 80);
            string bvid = Regex.IsMatch(_video?.Bvid ?? "", "^BV[0-9A-Za-z]{10}$") ? _video.Bvid : "unknown";
            PlaybackDiagnosticsLog.Record(phase + " generation=" + _partGeneration + " qn=" + playback.QualityId + " track=" + playback.VideoTrackIndex
                + " bvid=" + bvid + " cid=" + _currentCid
                + " sourceQn=" + (playback.SourceQualityId > 0 ? playback.SourceQualityId : playback.QualityId)
                + " codec=" + codec + " range=" + (playback.IsDolbyVision ? "DolbyVision" : playback.IsHdr10 ? "HDR10" : "SDR")
                + " outputRange=" + (playback.UsesSdrToneMapping ? "SDR-tone-mapped" : playback.IsHdr10 ? "HDR10" : "SDR")
                + " sdrToneMapping=" + playback.UsesSdrToneMapping
                + " expected=" + playback.VideoWidth + "x" + playback.VideoHeight
                + " reportedFps=" + playback.VideoFrameRate + " probeFps=" + playback.VideoFrameRateProbe
                + " nativeFps=" + playback.VideoFrameRateNative + " nativeFpsVerified=" + playback.NativeFrameRateVerified
                + " nativeTrial=" + playback.RequiresNativeFrameRateValidation + " audio=" + playback.AudioMode + detail);
        }

        private void StopMedia(bool resetDisplay = true)
        {
            ResetTemporaryPlaybackSpeed();
            ClosePausedRecommendations(false, true);
            QueuePlaybackHistoryFlush();
            CancelDisplayPlayRequest();
            _media.Pause();
            _sourceLoading = _sessionBuffering = _wantsPlayback = false;
            if (AppVersionInfo.IsTestBuild) _diagnosticBufferEvent = null;
            _activeDownloadSpeed = null;
            ResetPlaybackTransportDisplay();
            _playbackHealth.Reset();
            PlayerBusy.IsActive = false;
            BufferingOverlay.Visibility = Visibility.Collapsed;
            _restorePosition = null;
            ClearSeekPreview();
            _media.Source = null;
            _audioOnlyPlayback = false;
            ClearNativeFrameRateValidationPlaybackItem();
            if (_adaptivePlayback != null) { _adaptivePlayback.Dispose(); _adaptivePlayback = null; }
            else _source?.Dispose();
            _source = null;
            _splitAudio?.Dispose(); _splitAudio = null;
            _stream?.Dispose(); _stream = null;
            _ffmpegVideo?.Dispose(); _ffmpegVideo = null; _ffmpegItem = null;
            DisposeOfflineSource();
            Danmaku.Reset(); DanmakuBurst.Reset();
            StopDanmakuMask();
            _updatingSlider = true; SeekSlider.Value = 0; _updatingSlider = false;
            TimeLabel.Text = "0:00 / 0:00";
            if (resetDisplay) _ = ResetPlaybackDisplayAsync();
        }
        public void SuspendPlayback() { if (_backgroundAudio && _inBackground && _watching) { SuspendGamepadInput(); return; } ResetPlaybackBuffering(); DisposeCommentImages(); StopSectionMotion(); SuspendVideoInteractions(); StopCommentReactions(); LiveHub.StopRequests(); Cancel(ref _liveCts); ++_textInputRequest; _activeInlineTextInput?.Cancel(); AccountLibrary.StopRequests(); CreatorHub.StopRequests(); SuspendGamepadInput(); Cancel(ref _qualityCts); _playerInput.Reset(); _resumeAfterOpen = _wantsPlayback = false; _media.Pause(); DisablePointerCursor(); (_activeLoginDialog as AccountLoginDialog)?.Dispose(); _activeLoginDialog?.Hide(); FinishTvPanel(false); CloseActiveGeneralDialog(); }

        private async Task ShowSearchInputAsync()
        {
            try { await ShowSearchPageAsync(); }
            catch (Exception ex) { if (!_disposed) SetStatus("搜索页未能打开：" + Friendly(ex)); }
        }

        private async void CommentEntry_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            RememberCommentComposerPosition(FocusManager.GetFocusedElement() as Control);
            bool thread = _viewingReplies;
            if (thread && _replyComposerTarget == null) SelectReplyComposerTarget(_replyRoot);
            var editor = thread ? ReplyCommentInput : CommentInput;
            if (_dialogOpen || !editor.IsEnabled) return;
            try
            {
                editor = InlineNativeTextInputSession.ReplaceEditor(editor, 1000);
                if (thread) ReplyCommentInput = editor; else CommentInput = editor;
                editor.Tapped += CommentInput_Tapped;
                await ShowInlineTextInputAsync(editor, false);
            }
            catch (Exception ex) { if (!_disposed) SetStatus("评论输入未能打开：" + Friendly(ex)); }
            if (!_disposed && _watching && _playerUi.Drawer == PlayerDrawer.Comments)
            {
                if (!string.IsNullOrWhiteSpace(editor.Text)) FocusGamepadControl(thread ? SendReplyCommentButton : SendCommentButton);
                else RestoreCommentComposerPosition();
            }
        }

        private void InputPane_Showing(InputPane sender, InputPaneVisibilityEventArgs args) { _inputPaneVisible = true; }
        private void InputPane_Hiding(InputPane sender, InputPaneVisibilityEventArgs args) { _inputPaneVisible = false; }

        private bool LeaveTextInput()
        {
            var input = FocusManager.GetFocusedElement() as TextBox;
            if (!_inputPaneVisible && input == null) return false;
            _inputPane.TryHide();
            _inputPaneVisible = false;
            if (input != null && input.IsFocusEngaged) input.IsFocusEngaged = false;
            if (_liveVisible) LiveHub.RestoreFocus();
            else if (_creatorVisible) CreatorHub.RestoreFocus();
            else if (_watching && _playerUi.Drawer == PlayerDrawer.Comments)
            { if (_viewingReplies) RepliesBackButton.Focus(FocusState.Programmatic); else CommentsCloseButton.Focus(FocusState.Programmatic); }
            else if (_watching) PlayPauseButton.Focus(FocusState.Programmatic);
            else HomeButton.Focus(FocusState.Programmatic);
            return true;
        }

        private async void Back_Requested(object sender, BackRequestedEventArgs e)
        {
            if (_disposed) return;
            if (ScreenSaverConsumesInput()) { e.Handled = true; return; }
            if (HandleRelayPairingKey(VirtualKey.GamepadB)) { e.Handled = true; return; }
            if (_dialogOpen)
            {
                e.Handled = true;
                if (OwnsTvPanelNavigation)
                {
                    HandleTvPanelKey(VirtualKey.GamepadB, false);
                    return;
                }
                _lastBack = DateTimeOffset.UtcNow;
                if (_commentImages?.IsOpen == true) _commentImages.RequestBack();
                else if (_creatorVisible && CreatorHub.IsImageOpen) CreatorHub.RequestImageBack();
                else if (_activeInlineTextInput != null) _activeInlineTextInput.RequestBack();
                else if (_activeLoginDialog is AccountLoginDialog accountLogin) accountLogin.RequestBack();
                else if (_activeGeneralDialog is CommentReaderDialog commentReader) commentReader.RequestBack();
                else if (_activeGeneralDialog is NativeTextInputDialog composer) composer.RequestBack();
                else { _activeLoginDialog?.Hide(); _activeGeneralDialog?.Hide(); }
                return;
            }
            // Claim navigation before the awaited request; otherwise Xbox may
            // perform its own back navigation while the feed is being loaded.
            e.Handled = true;
            e.Handled = await HandleBackAsync();
        }
        private async Task<bool> HandleBackAsync()
        {
            if (_adjustingVolume) { _adjustingVolume = false; UpdateVolumeLabel(); FocusGamepadControl(VolumeButton); return true; }
            var now = DateTimeOffset.UtcNow;
            // Some Xbox shells deliver the same B to both CoreWindow and system back.
            if (now - _lastBack < TimeSpan.FromMilliseconds(250)) return true;
            _lastBack = now;
            ++_textInputRequest;
            if (LeaveTextInput()) return true;
            if (_pausedRecommendationsVisible) { ClosePausedRecommendations(); return true; }
            if (_liveVisible)
            {
                if (LiveHub.Back()) return true;
                if (_liveReturnsToLibrary) ReturnToAccountLibraryFromVideo();
                else await ShowRecommendationsAsync();
                return true;
            }
            if (_libraryVisible)
            {
                if (!AccountLibrary.Back()) await CloseAccountLibraryAsync();
                return true;
            }
            if (_creatorVisible)
            {
                if (!CreatorHub.Back()) await CloseCreatorAsync();
                return true;
            }
            if (!_watching)
            {
                if (!_feedNavigation.CanReturnToRecommendations) return false;
                if (!_feedNavigation.IsSearch && _feedNavigation.Section == _feedNavigation.Home)
                {
                    CaptureVisibleHomeFeedPosition();
                    _feedNavigation.SelectSection(_feedNavigation.Home);
                    await LoadFeedAsync();
                }
                else await ShowRecommendationsAsync();
                return true;
            }
            if (_playerUi.Drawer == PlayerDrawer.Comments && ExitCommentActions()) return true;
            if (_playerUi.Drawer == PlayerDrawer.Comments && _viewingReplies) { ReturnToMainComments(); return true; }
            if (_playerUi.Drawer == PlayerDrawer.Interactions && InteractionSide.Back()) return true;
            if (_playerUi.Drawer != PlayerDrawer.None) { CloseDrawer(); return true; }
            if (CancelAutoNextNotice()) return true;
            var action = _playerUi.Back(now);
            if (action == PlayerBackAction.LeaveVideo)
            {
                if (_videoReturnsToCreator) ReturnToCreatorFromVideo();
                else if (_videoReturnsToLibrary) ReturnToAccountLibraryFromVideo();
                else await GoHomeAndRestoreFeedAsync();
            }
            else
            {
                _playerInput.UsePlayback();
                ApplyPlayerUi();
                if (action == PlayerBackAction.CloseDrawer) PlayPauseButton.Focus(FocusState.Programmatic);
                else PlayerSurface.Focus(FocusState.Programmatic);
            }
            return true;
        }
        private async void Core_KeyDown(CoreWindow sender, KeyEventArgs e)
        {
            if (IsPhysicalKeyboardKey(e.VirtualKey)) ControlHints.ObserveKeyboard();
            else ControlHints.ObserveGamepad();
            await DispatchCoreKeyDownAsync(e.VirtualKey, e.KeyStatus.WasKeyDown, handled => e.Handled = handled);
        }

        // The CoreWindow key path, shared by real input and the test-build
        // remote-control simulator (which has no KeyEventArgs to hand over).
        private async Task DispatchCoreKeyDownAsync(VirtualKey key, bool repeat, Action<bool> setHandled)
        {
            if (ScreenSaverConsumesInput()) { setHandled(true); return; }
            if (HandleRelayPairingKey(key)) { setHandled(true); return; }
            if (OwnsTvPanelNavigation)
            {
                setHandled((RawGamepadOwnsNavigation && IsGamepadNavigationKey(key) && !IsRemoteDirection(key) && !IsRemoteAlias(key))
                    || HandleTvPanelKey(key, repeat));
                return;
            }
            if (HandlePlaybackSpeedKey(key, true)) { setHandled(true); return; }
            if (HandleViewingChord(key, repeat)) { setHandled(true); return; }
            if (_dialogOpen || _disposed) return;
            // Leave B and the other gamepad buttons to the native keyboard while it is open.
            if (_inputPaneVisible || IsNativeGamepadEditorActive) return;
            if (HandleScreenshotKey(key, repeat)) { setHandled(true); return; }
            if (HandleDanmakuPerfKey(key, repeat)) { setHandled(true); return; }
            if (await HandleRemoteMediaKeyAsync(key, repeat)) { setHandled(true); return; }
            if (_libraryVisible && !repeat && (key == VirtualKey.GamepadY || key == VirtualKey.Delete) && AccountLibrary.DeleteScreenshots()) { setHandled(true); return; }
            if (HandleSearchShortcut(key, repeat)) { setHandled(true); return; }
            if (_pausedRecommendationsVisible && (key == VirtualKey.GamepadX || key == VirtualKey.GamepadY || key == VirtualKey.F3))
                ClosePausedRecommendations(false);
            if (HandleAuxiliaryGamepadKey(key, repeat)) { setHandled(true); return; }
            if (IsGamepadNavigationKey(key))
            {
                ExitPointerMode();
                if (TryRemoteSeek(key)) { setHandled(true); return; }
                if (RawGamepadOwnsNavigation && !IsRemoteDirection(key) && !IsRemoteAlias(key)) { setHandled(true); return; }
                if (HandleUnroutedGamepadKey(key, repeat)) { setHandled(true); return; }
            }
            if (key == VirtualKey.GamepadB || key == VirtualKey.Escape)
            {
                setHandled(true);
                setHandled(await HandleBackAsync());
            }
            else if (key == VirtualKey.GamepadY || key == VirtualKey.F3)
            {
                setHandled(true);
                if (!repeat) await ShowSearchInputAsync();
            }
            else if (_libraryVisible) { if (key == VirtualKey.GamepadX) { setHandled(true); await AccountLibrary.WriteActivityCommentAsync(); } return; }
            else if (key == VirtualKey.GamepadX && (_watching || _creatorVisible))
            {
                setHandled(true);
                if (_creatorVisible) await CreatorHub.WriteCommentAsync();
                else if (!TryOpenCommentComposer()) DanmakuEntry_Click(this, new RoutedEventArgs());
            }
            else if (_watching && !_creatorVisible) _playerUi.Touch(DateTimeOffset.UtcNow);
        }

        private void Core_KeyUp(CoreWindow sender, KeyEventArgs args) => DispatchCoreKeyUp(args.VirtualKey, handled => args.Handled = handled);

        private void DispatchCoreKeyUp(VirtualKey key, Action<bool> setHandled)
        {
            if (HandlePlaybackSpeedKey(key, false)) { setHandled(true); return; }
            ReleaseViewingChord(key);
            if (OwnsTvPanelNavigation && PlayerConfirmKey(key))
            {
                if (!RawGamepadOwnsNavigation || !IsGamepadNavigationKey(key) || IsRemoteAlias(key)) _tvPanelGate.KeyUp();
                _playerInput.ConfirmKeyUp(DateTimeOffset.UtcNow);
                setHandled(true);
                return;
            }
            if (RawGamepadOwnsNavigation && IsGamepadNavigationKey(key) && !IsRemoteAlias(key)) { setHandled(true); return; }
            if (PlayerConfirmKey(key)) _playerInput.ConfirmKeyUp(DateTimeOffset.UtcNow);
        }

        private async void Video_ItemClick(object sender, ItemClickEventArgs e) { if (!IgnorePlayerClick() && e.ClickedItem is VideoItem item) { if (item is AccountLibraryItem season && season.IsSeason) await ShowEpisodeChoicesAsync(season); else if (item is ArticleItem article) await ShowArticleAsync(article); else await OpenVideoAsync(item.Bvid, item.Title); } }
        private async void Home_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await SelectSectionAsync(HomeSection.Recommendations); }
        private async void BackToFeed_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            if (_videoReturnsToCreator) ReturnToCreatorFromVideo();
            else if (_videoReturnsToLibrary) ReturnToAccountLibraryFromVideo();
            else await GoHomeAndRestoreFeedAsync();
        }
        private async void SearchFocus_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await ShowSearchInputAsync(); }
        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            if (_activeInlineTextInput != null && ReferenceEquals(_inlineTextEditor, SearchInput))
            { _activeInlineTextInput.Complete(true); return; }
            if (IgnorePlayerClick()) return;
            if (!string.IsNullOrWhiteSpace(SearchInput.Text)) await SearchAsync();
            else await ShowSearchInputAsync();
        }
        private async void SearchVideos_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await SelectSearchModeAsync(FeedSearchMode.Videos); }
        private async void SearchAnime_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await SelectSearchModeAsync(FeedSearchMode.Anime); }
        private async void SearchFilm_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await SelectSearchModeAsync(FeedSearchMode.Film); }
        private async void SearchCreator_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await SelectSearchModeAsync(FeedSearchMode.Users); }
        private async void SearchArticles_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await SelectSearchModeAsync(FeedSearchMode.Articles); }
        private async void SearchFilter_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            try { await ShowSearchFilterAsync(); }
            catch (Exception ex) { if (!_disposed) SetStatus("筛选面板未能打开：" + Friendly(ex)); }
        }
        private async void SearchInput_KeyDown(object sender, KeyRoutedEventArgs e) { if (e.Key == VirtualKey.Enter) { e.Handled = true; await SearchAsync(); } }
        private async void Refresh_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await RefreshFeedAsync(); }
        private async void PreviousPage_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick() && PreviousPage.IsEnabled && _feedNavigation.PreviousPage()) await LoadFeedAsync(); }
        private async void NextPage_Click(object sender, RoutedEventArgs e) { if (IgnorePlayerClick() || !NextPage.IsEnabled) return; _feedNavigation.NextPage(); await LoadFeedAsync(); }
        private async void MoreComments_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await LoadCommentsAsync(_commentPage == 0 || _commentsNeedRetry); }
        private async void RefreshComments_Click(object sender, RoutedEventArgs e) { if (!IgnorePlayerClick()) await LoadCommentsAsync(true); }
        private async void RetryPlayback_Click(object sender, RoutedEventArgs e) { if (IgnorePlayerClick()) return; if (PaywallVisible && _video != null) { await RetryAfterPaywallAsync(); return; } if (_video != null) await LoadPartAsync(_currentCid); else if (_requestedBvid != null) await OpenVideoAsync(_requestedBvid, _requestedTitle, _playingEpisodeItem == null ? null : new CreatorPlaybackBookmark { Episode = _playingEpisodeItem, Cid = _playingEpisodeItem.Cid, Playing = true, Quality = _preferredQuality }); }
        private async void OfficialVideo_Click(object sender, RoutedEventArgs e)
        {
            if (IgnorePlayerClick()) return;
            if (string.IsNullOrWhiteSpace(_requestedBvid) && !(_playingEpisodeItem?.EpisodeId > 0)) return;
            try
            {
                bool opened = await Launcher.LaunchUriAsync(new Uri(_playingEpisodeItem?.EpisodeId > 0
                    ? "https://www.bilibili.com/bangumi/play/ep" + _playingEpisodeItem.EpisodeId
                    : "https://www.bilibili.com/video/" + Uri.EscapeDataString(_requestedBvid)));
                SetStatus(opened ? "已请求打开官网视频。官网如提示验证，请按页面指引完成。" : "无法打开浏览器，请在手机或电脑的 Bilibili 官网查看 " + _requestedBvid);
            }
            catch (Exception ex) { SetStatus("打开官网失败：" + Friendly(ex)); }
        }

        private const string ReleaseNotesShownKey = "releaseNotesShownPackage";

        // 更新日志 pops up once on the first launch of each installed package
        // version (first install or after an update); there is no button.
        private async Task ShowReleaseNotesOnceAsync()
        {
            var settings = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            string current = AppVersionInfo.PackageVersion;
            if (settings.TryGetValue(ReleaseNotesShownKey, out var shown) && shown as string == current) return;
            // Something else (e.g. a phone cast) took the screen: try next launch.
            if (_disposed || _dialogOpen || WatchView.Visibility == Visibility.Visible) return;
            settings[ReleaseNotesShownKey] = current;
            await ShowReleaseNotesAsync();
            if (!_disposed && WatchView.Visibility != Visibility.Visible) RestoreHomeGamepadFocus();
        }

        // Store update notes (newest first), then the version and the
        // controller help.
        private async Task ShowReleaseNotesAsync()
        {
            var light = AppTheme.Brush(255, 0xF2, 0xF2, 0xF7);
            var body = new StackPanel { Spacing = 10, MaxWidth = 1100, HorizontalAlignment = HorizontalAlignment.Center };
            void Heading(string text, double top) => body.Children.Add(new TextBlock { Text = text, FontSize = 26, FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = light, Margin = new Thickness(0, top, 0, 2) });
            void Paragraph(string text, double size = 19) => body.Children.Add(new TextBlock { Text = text, FontSize = size, LineHeight = size * 1.6,
                Foreground = light, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = "当前版本 " + AppVersionInfo.DisplayVersion + " · 安装包 " + AppVersionInfo.PackageVersion,
                FontSize = 16, Opacity = .7, Foreground = light });
            for (int index = 0; index < ReleaseNotes.Versions.Length; ++index)
            {
                Heading(ReleaseNotes.Versions[index], index == 0 ? 6 : 26);
                foreach (var item in ReleaseNotes.Items[index]) Paragraph("•  " + item);
            }
            Heading(ControlHints.HelpHeading, 26);
            Paragraph(ControlHints.HelpBody +
                "首页刷新换一批推荐，服务端识别账号后显示为你推荐。\n评论支持头像、点赞、表情、回复及逐条滚动。\n播放时闲置 5 秒隐藏控件，方向键或左摇杆重新显示。\n搜索和评论使用系统原生键盘，取消后可重新打开。\n先扫码登录，再发布评论或弹幕。\n底栏「互动」可点赞、投币、选择收藏夹和确认三连。\n三连最多使用2枚硬币，收藏到默认收藏夹；提交未确认时先刷新。\nUP头像/名字或互动侧栏的主页入口可浏览投稿和动态。\n\n第三方客户端，与哔哩哔哩和微软无隶属关系。画质和内容访问由平台及账号权限决定。", 17);
            if (AppVersionInfo.IsTestBuild) Paragraph("手柄输入诊断\n" + GamepadDiagnostics, 15);

            double width = TvPanelBox.Width;
            var alignment = TvPanelBox.HorizontalAlignment;
            TvPanelBox.Width = double.NaN; TvPanelBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            _tvPanelScrollsContent = true;
            // Up / down (and the right stick) scroll; there is nothing to select.
            _tvPanelGridNavigation = (direction, focused) =>
            {
                if (direction == PlayerDirection.Up || direction == PlayerDirection.Down)
                    TvPanelScroll.ChangeView(null, Math.Max(0, TvPanelScroll.VerticalOffset + (direction == PlayerDirection.Down ? 320 : -320)), null, false);
                if (FocusManager.GetFocusedElement() != TvPanelCloseButton) FocusGamepadControl(TvPanelCloseButton);
                return true;
            };
            try { await ShowTvPanelAsync(ControlHints.ReleaseNotesScroll, body, new List<Button>()); }
            catch (Exception ex) { SetStatus("更新日志未能打开：" + Friendly(ex)); }
            finally
            {
                _tvPanelGridNavigation = null; _tvPanelScrollsContent = false;
                TvPanelBox.Width = width; TvPanelBox.HorizontalAlignment = alignment;
            }
        }

        private void SetBusy(bool busy) { _busyCount = Math.Max(0, _busyCount + (busy ? 1 : -1)); Busy.IsActive = _busyCount > 0; }
        private void SetStatus(string text)
        {
            if (_watching && !_creatorVisible && !_libraryVisible)
            {
                WatchStatus.Text = text;
                WatchStatus.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
                return;
            }
            StatusText.Text = text;
            ToolTipService.SetToolTip(StatusText, text);
        }
        private static string Friendly(Exception ex) => ex is TaskCanceledException ? "请求超时，请检查网络后重试" : Shorten(ex.Message, 160);
        private static string PlaybackFailureText(Exception ex)
        {
            var apiError = ex as BilibiliApiException;
            bool restricted = apiError != null && (apiError.Code == 403 || apiError.Code == 412 || apiError.Code == 429 || apiError.Code == -352 || apiError.Code == -412 || apiError.Code == -509);
            return Friendly(ex) + (restricted
                ? "\n可稍后重试，或选择「官网打开」查看是否需要验证。\n扫码登录不保证解除访问限制。"
                : "\n请选择「重试」，或选择「官网打开」查看视频。按 " + ControlHints.BackKey + " 返回。");
        }
        private static string Shorten(string value, int length) => string.IsNullOrEmpty(value) ? "未知错误" : value.Length <= length ? value : value.Substring(0, length) + "…";
        private static string FormatTime(TimeSpan time) => MediaTimeFormatter.Format(time);
        private static void Cancel(ref CancellationTokenSource source) { var old = source; source = null; if (old != null) { old.Cancel(); old.Dispose(); } }

        private async void Page_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_disposed) return;
            StopSectionMotion();
            var historyFlush = FlushPlaybackHistoryAsync();
            _disposed = true;
            StopCastReceiver();
            StopRelayLink();
            DisposeCommentImages();
            StopCommentReactions(true);
            CloseActiveGeneralDialog();
            _activeInlineTextInput?.Cancel();
            FinishTvPanel(false);
            InteractionSide.StopRequests();
            HideLiveSection();
            ++_textInputRequest;
            _clock.Stop();
            AccountLibrary.ClearAccount();
            CreatorHub.StopRequests();
            StopGamepadInput();
            Cancel(ref _danmakuSyncCts);
            StopDanmakuMask();
            _danmakuMaskController?.Dispose();
            Cancel(ref _qualityCts);
            Cancel(ref _feedCts); Cancel(ref _watchCts); Cancel(ref _partCts); Cancel(ref _replyCts);
            DisposeViewingExperience();
            DisposeDesktop();
            DisposeScreenSaver();
            ClosePausedRecommendations(false, true);
            ControlHints.ModeChanged -= ControlHints_ModeChanged;
            Window.Current.CoreWindow.KeyDown -= Core_KeyDown;
            Window.Current.CoreWindow.KeyUp -= Core_KeyUp;
            SystemNavigationManager.GetForCurrentView().BackRequested -= Back_Requested;
            _inputPane.Showing -= InputPane_Showing;
            _inputPane.Hiding -= InputPane_Hiding;
            _media.MediaOpened -= Media_Opened;
            _media.MediaFailed -= Media_Failed;
            _media.MediaEnded -= Media_Ended;
            _media.PlaybackSession.PlaybackStateChanged -= Playback_StateChanged;
            _media.PlaybackSession.NaturalVideoSizeChanged -= Playback_NaturalVideoSizeChanged;
            _media.PlaybackSession.BufferingStarted -= Playback_BufferingStarted;
            _media.PlaybackSession.BufferingEnded -= Playback_BufferingEnded;
            DisablePointerCursor();
            StopMedia();
            _media.Dispose();
            Danmaku.Dispose();
            await historyFlush;
            StopPlaybackHistory();
            _api.PlaybackDiagnostic -= PlaybackDiagnosticsLog.Record;
            _api.Dispose();
        }
    }
}
