using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiliXbox.Models;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BiliXbox.Controls
{
    public sealed partial class AccountLibraryView
    {
        public void OpenHistory()
        {
            if (!HasAccount) return;
            if (_state.Pane == LibraryPane.History) { RestoreFocus(); return; }
            OpenSection(LibraryPane.History);
        }

        public void OpenFavorites()
        {
            if (!HasAccount) return;
            if (_state.Pane == LibraryPane.Folders) { RestoreFocus(); return; }
            OpenSection(LibraryPane.Folders);
        }

        public void OpenActivity()
        {
            if (!HasAccount) return;
            if (_state.Pane == LibraryPane.Activity) { RestoreFocus(); return; }
            OpenSection(LibraryPane.Activity);
        }

        // The open favorites folder or 稍后再看 as a play queue (every loaded page), else null.
        public LibraryPlaylist CurrentPlaylist()
        {
            if (!HasAccount || _state.Pages.Count == 0) return null;
            if (_state.Pane == LibraryPane.Favorites && _state.FolderId > 0)
                return new LibraryPlaylist(LibraryPlaylistKind.Favorites, _state.FolderId, _state.Title, _accountMid, _state.Pages);
            if (_state.Pane == LibraryPane.WatchLater)
                return new LibraryPlaylist(LibraryPlaylistKind.WatchLater, 0, _state.Title, _accountMid, _state.Pages);
            return null;
        }

        private void OpenSection(LibraryPane pane)
        {
            if (!HasAccount) return;
            string title = pane == LibraryPane.WatchLater ? "稍后再看" : pane == LibraryPane.Activity ? "UP 动态" : pane == LibraryPane.History ? "播放历史" : pane == LibraryPane.Folders ? "收藏夹" : "追番追剧";
            Push(new ViewState { Pane = pane, Title = title }); Run(RefreshAsync);
        }

        private void OpenFolder(FavoriteFolder folder)
        {
            if (!HasAccount || _busy || folder == null || folder.Id <= 0) return;
            Push(new ViewState { Pane = LibraryPane.Favorites, Title = folder.Title, FolderId = folder.Id }); Run(RefreshAsync);
        }

        private void SwitchFollows(bool drama)
        {
            if (_state.Pane != LibraryPane.Follows || _state.Drama == drama || !HasAccount) return;
            ++_openGeneration; _openingItem = false;
            CancelLoad(); _state.Drama = drama; _state.Pages.Clear(); _state.PageIndex = _state.SelectedIndex = 0;
            _state.Notice = ""; Render(); Run(RefreshAsync);
        }

        // 播放历史: 全部, or only the live rooms.
        private void SwitchHistory(bool liveOnly)
        {
            if (_state.Pane != LibraryPane.History || _state.LiveOnly == liveOnly || !HasAccount) return;
            ++_openGeneration; _openingItem = false;
            CancelLoad(); _state.LiveOnly = liveOnly; _state.Pages.Clear(); _state.PageIndex = _state.SelectedIndex = 0;
            _state.Notice = ""; Render(); Run(RefreshAsync);
        }

        private void Push(ViewState state)
        {
            ++_openGeneration; _openingItem = false;
            RememberSelection(); CancelLoad(); _trail.Push(_state); _state = state; _lastFocus = null;
            if (state.Pane == LibraryPane.Activity) BeginActivityVisit();
            Render(); if (state.Pane == LibraryPane.Activity) RestoreActivityFocus(); else if (state.Pane == LibraryPane.Offline) FocusOffline(); else if (state.Pane == LibraryPane.Screenshots) FocusScreenshots(); else Focus(_refresh);
        }

        public bool Back()
        {
            if (_state.Pane == LibraryPane.Screenshots && _screenshotView.Back()) return true;
            if (_state.Pane == LibraryPane.Activity && BackActivity()) return true;
            if (_state.Pane == LibraryPane.Activity) EndActivityVisit();
            if (_trail.Count == 0) return false;
            ++_openGeneration; _openingItem = false;
            CancelLoad(); _state = _trail.Pop(); _lastFocus = null; Render(); RestoreFocus(); return true;
        }

        private async Task RefreshAsync()
        {
            if (!EnsureSession() || _state.Pane == LibraryPane.Overview || _state.Pane == LibraryPane.Offline || _state.Pane == LibraryPane.Screenshots) return;
            var state = _state;
            if (state.Pane == LibraryPane.Activity)
            {
                EnsureActivityReadAccount();
                if (_authorPage == 0) await LoadActivityAuthorsAsync();
                _ = RefreshActivityUnreadAsync(_activityCts, _accountMid);
                return;
            }
            if (state.Pane == LibraryPane.Folders)
            {
                await LoadAsync(state, async token =>
                {
                    var folders = await _api.GetFavoriteFoldersAsync(token);
                    return () => { state.Folders = folders; state.Notice = ""; state.SelectedIndex = 0; };
                });
            }
            else if (state.Pane == LibraryPane.Episodes)
            {
                await LoadAsync(state, async token =>
                {
                    var season = await _api.GetSeasonDetailAsync(state.SeasonId, 0, token);
                    // 继续观看 comes first (and is focused); the episodes follow in the chosen order.
                    return () => { state.Episodes = SeasonEpisodes.LibraryList(season); state.Title = season.Title
                        + (SeasonEpisodes.Descending ? " · 倒序" : ""); state.Notice = season.Notice; state.SelectedIndex = 0; };
                });
            }
            else await LoadPageAsync(state, 0, true);
        }

        private async Task ChangePageAsync(int delta)
        {
            if (_busy || delta == 0 || !EnsureSession()) return;
            var state = _state; int index = state.PageIndex + delta;
            if (index < 0) return;
            if (index < state.Pages.Count)
            {
                ++_focusGeneration; state.PageIndex = index; state.SelectedIndex = 0;
                state.Notice = state.Pages[index].Notice; Render(); FocusFirst(); return;
            }
            if (delta > 0 && CurrentPage?.HasMore == true) await LoadPageAsync(state, index, false);
        }

        private async Task LoadPageAsync(ViewState state, int index, bool reset)
        {
            if (!reset && (index != state.Pages.Count || index == 0)) return;
            var previous = index > 0 ? state.Pages[index - 1] : null;
            await LoadAsync(state, async token =>
            {
                AccountLibraryPage page;
                if (state.Pane == LibraryPane.WatchLater) page = await _api.GetWatchLaterAsync(previous?.NextPage ?? 1, token);
                else if (state.Pane == LibraryPane.History) page = await _api.GetHistoryAsync(previous?.NextCursor ?? "", token, state.LiveOnly);
                else if (state.Pane == LibraryPane.Favorites) page = await _api.GetFavoriteItemsAsync(state.FolderId, previous?.NextPage ?? 1, token);
                else page = await _api.GetFollowedSeasonsAsync(state.Drama, previous?.NextPage ?? 1, token);
                return () =>
                {
                    if (reset) state.Pages.Clear();
                    state.Pages.Add(page); state.PageIndex = index; state.SelectedIndex = 0; state.Notice = page.Notice;
                };
            });
        }

        private async Task LoadAsync(ViewState state, Func<CancellationToken, Task<Action>> request, bool focusFirst = true)
        {
            if (!EnsureSession()) return;
            CancelLoad();
            var session = _sessionCts;
            var owner = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            _loadCts = owner; _busy = true; Render(); Focus(_back);
            try
            {
                var apply = await request(owner.Token);
                if (!IsCurrent(state, session, owner)) return;
                apply();
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!IsCurrent(state, session, owner)) return;
                state.Notice = "读取失败：" + Friendly(ex) + "。可选择刷新重试。";
            }
            finally
            {
                if (ReferenceEquals(_loadCts, owner))
                {
                    _loadCts = null; _busy = false; owner.Dispose();
                    if (ReferenceEquals(state, _state) && HasAccount)
                    {
                        Render();
                        if (focusFirst) FocusFirst(); else RestoreFocus();
                    }
                }
            }
        }

        private async Task OpenItemAsync(AccountLibraryItem item)
        {
            if (!HasAccount || _busy || _openingItem || item == null) return;
            if (item.IsSeason && item.EpisodeId <= 0 && item.SeasonId > 0)
            {
                Push(new ViewState { Pane = LibraryPane.Episodes, Title = item.Title, SeasonId = item.SeasonId });
                await RefreshAsync(); return;
            }
            // The 继续观看 card stands for the real episode it points at.
            if (item.Key.StartsWith(SeasonEpisodes.ResumeKeyPrefix, StringComparison.Ordinal))
                item = _state.Episodes.FirstOrDefault(entry => entry.EpisodeId == item.EpisodeId
                    && !entry.Key.StartsWith(SeasonEpisodes.ResumeKeyPrefix, StringComparison.Ordinal)) ?? item;
            RememberSelection();
            int generation = ++_openGeneration; long account = _accountMid; var state = _state;
            _openingItem = true;
            try
            {
                // History rows can identify a licensed episode without its
                // aid/cid. Resolve it through the actual season response before
                // applying availability checks or requesting playback.
                if (item.EpisodeId > 0 && (item.Aid <= 0 || item.Cid <= 0))
                {
                    var original = item; AccountLibraryItem resolved = null;
                    await LoadAsync(state, async token =>
                    {
                        var season = await _api.GetSeasonDetailAsync(original.SeasonId, original.EpisodeId, token);
                        var episode = season.Episodes.FirstOrDefault(entry => entry.EpisodeId == original.EpisodeId);
                        if (episode == null) throw new InvalidOperationException("未能读取历史记录对应的剧集。");
                        return () => { resolved = episode; resolved.ProgressSeconds = original.ProgressSeconds; state.Notice = season.Notice; };
                    }, false);
                    if (generation != _openGeneration || !ReferenceEquals(state, _state) || account != _accountMid || !HasAccount || resolved == null) return;
                    item = resolved;
                }
                if (!item.IsPlayable || (item.EpisodeId <= 0 && item.RoomId <= 0 && string.IsNullOrWhiteSpace(item.Bvid)))
                {
                    _state.Notice = string.IsNullOrWhiteSpace(item.UnavailableReason) ? "此内容暂时无法播放。" : item.UnavailableReason;
                    Render(); return;
                }
                var handler = OpenItemRequested;
                if (handler != null) await handler(item);
            }
            finally { if (generation == _openGeneration) _openingItem = false; }
        }

        private bool EnsureSession()
        {
            if (!HasAccount)
            {
                ClearAccount(); _subtitle.Text = "登录已失效，请返回后重新登录。"; Render(); return false;
            }
            if (_sessionCts == null || _sessionCts.IsCancellationRequested) _sessionCts = new CancellationTokenSource();
            if (_state.Pane == LibraryPane.Activity && (_activityCts == null || _activityCts.IsCancellationRequested))
            { Cancel(ref _activityCts); _activityCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token); }
            return true;
        }

        private bool IsCurrent(ViewState state, CancellationTokenSource session, CancellationTokenSource owner) =>
            ReferenceEquals(state, _state) && ReferenceEquals(session, _sessionCts) && ReferenceEquals(owner, _loadCts)
            && !owner.IsCancellationRequested && HasAccount;

        private void CancelLoad()
        {
            Cancel(ref _loadCts); _busy = false; ++_focusGeneration; _pendingList = null; _pendingIndex = -1;
        }

        private async void Run(Func<Task> request)
        {
            var state = _state; long account = _accountMid;
            try { await request(); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!ReferenceEquals(state, _state) || account != _accountMid || !HasAccount) return;
                _state.Notice = "操作失败：" + Friendly(ex); Render();
            }
        }

        private static string Friendly(Exception ex) => (ex?.Message ?? "未知错误").Replace("\r", " ").Replace("\n", " ");
    }
}
