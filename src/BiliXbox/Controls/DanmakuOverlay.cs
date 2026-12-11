using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using BiliXbox.Models;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BiliXbox.Controls
{
    /// <summary>
    /// A bounded, non-interactive danmaku surface whose coordinates follow media time.
    /// Call Update on the UI thread whenever the player's position or state changes.
    /// </summary>
    public sealed class DanmakuOverlay : Canvas, IDisposable
    {
        private const int MaximumEntries = 100000;
        private const int MaximumDuePerFrame = 96;
        private const int MaximumAdmissionsPerFrame = 12;
        private const double FixedLifetime = 4.5;
        private const double SeekThreshold = 0.75;
        private const double MaximumLeadSeconds = 0.25;
        // With compositor-driven motion the UI thread only admits new
        // messages; it does not need to run on every display frame.
        private const double AdmissionIntervalSeconds = 0.05;

        private readonly List<Entry> _sourceEntries = new List<Entry>();
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly List<Visual> _visuals = new List<Visual>();
        private readonly Stack<Visual> _pool = new Stack<Visual>();
        private readonly Dictionary<int, SolidColorBrush> _brushes = new Dictionary<int, SolidColorBrush>();
        private readonly List<double> _scrollRows = new List<double>(), _topRows = new List<double>(), _bottomRows = new List<double>();
        private DanmakuSettings _settings = DanmakuSettings.Default;
        private DanmakuFilter _filter = new DanmakuFilter(null);
        private readonly Stopwatch _playbackClock = new Stopwatch();
        private int _nextEntry;
        private double _anchorSeconds;
        private double _lastRenderedSeconds;
        private double _lastSampleSeconds;
        private double _playbackRate = 1;
        private double _clockRate = 1;
        private double _lineHeight = 36;
        private double _fontSize = 24;
        private bool _hasPosition;
        private bool _isPlaying;
        private bool _isLoaded;
        private bool _rendering;
        private bool _disposed;
        private readonly Stopwatch _admissionClock = Stopwatch.StartNew();
        private IDanmakuSprites _sprites;
        private bool _spritesFailed;
        private readonly Stopwatch _workClock = new Stopwatch();
        private DanmakuPerfSample _perf;

        public DanmakuOverlay()
        {
            IsHitTestVisible = false;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            SizeChanged += OnSizeChanged;
        }

        // Installed by the app; offline tests leave it unset (no edge drawn).
        internal static IDanmakuStrokeRenderer StrokeRenderer { get; set; }
        // Installed by the app; offline tests leave it unset and scrolling
        // messages are moved by per-frame transform writes instead.
        internal static IDanmakuMotion Motion { get; set; }
        // Installed by the app: plain-text messages are drawn once into GPU
        // surfaces and moved by the compositor, with no XAML element per
        // message. Offline tests leave it unset (XAML text path).
        internal static Func<Canvas, Action, IDanmakuSprites> SpriteFactory { get; set; }
        // Test builds can switch back to the XAML text path for comparison.
        internal static bool SpritesEnabled { get; set; } = true;
        internal string RenderMode => Sprites != null ? "合成器" : "XAML";

        private IDanmakuSprites Sprites
        {
            get
            {
                if (!SpritesEnabled || SpriteFactory == null || _spritesFailed || _disposed) return null;
                if (_sprites == null)
                {
                    try { _sprites = SpriteFactory(this, OnSpritesLost); }
                    catch (Exception) { _sprites = null; }
                    if (_sprites == null) { _spritesFailed = true; return null; }
                    _sprites.Resize(ActualWidth, ActualHeight);
                    _sprites.Opacity = _settings.Opacity;
                }
                return _sprites;
            }
        }

        // The GPU device was replaced: every drawn surface is gone. Redraw
        // the messages that are due now, as after a resize.
        private void OnSpritesLost()
        {
            if (_disposed) return;
            ClearVisuals();
            double seconds = CurrentSeconds();
            _nextEntry = LowerBound(Math.Max(0, seconds - SeekThreshold));
            Render(seconds, true);
        }

        // Switches between the compositor and XAML text paths (test builds).
        internal void RefreshRenderer()
        {
            if (_disposed) return;
            var retained = new List<Entry>();
            foreach (var visual in _visuals) retained.Add(visual.Entry);
            ClearVisuals();
            if (!SpritesEnabled && _sprites != null) { _sprites.Dispose(); _sprites = null; }
            double seconds = CurrentSeconds();
            foreach (var entry in retained) TryShow(entry, seconds);
            Render(seconds, true);
        }

        // Counters since the previous call (test-build performance display).
        internal DanmakuPerfSample TakePerfSample()
        {
            var sample = _perf;
            sample.Visible = _visuals.Count;
            _perf = new DanmakuPerfSample();
            return sample;
        }

        public DanmakuSettings Settings => _settings;
        internal Func<IReadOnlyList<CommentContentPart>, double, double, int, FrameworkElement> RichContentFactory { get; set; }
        public int IgnoredRuleCount => _filter.IgnoredRuleCount;

        // Null rules retain the current account rules; an empty list clears them.
        public void ApplySettings(DanmakuSettings settings, IReadOnlyList<DanmakuBlockRule> rules = null)
        {
            if (_disposed) return;
            var previous = _settings;
            _settings = settings ?? DanmakuSettings.Default;
            if (rules != null) _filter = new DanmakuFilter(rules);
            bool refilter = rules != null || previous.ShowScrolling != _settings.ShowScrolling || previous.ShowTop != _settings.ShowTop ||
                previous.ShowBottom != _settings.ShowBottom || previous.ShowColor != _settings.ShowColor || previous.MergeDuplicates != _settings.MergeDuplicates;
            bool relayout = previous.AreaFraction != _settings.AreaFraction || previous.FontScale != _settings.FontScale ||
                previous.AvoidCenter != _settings.AvoidCenter || previous.ShowScrolling != _settings.ShowScrolling ||
                previous.ShowTop != _settings.ShowTop || previous.ShowBottom != _settings.ShowBottom ||
                previous.TopMargin != _settings.TopMargin;
            bool rebuild = refilter || relayout || previous.SpeedScale != _settings.SpeedScale ||
                previous.PreventOverlap != _settings.PreventOverlap || previous.DensityLimit != _settings.DensityLimit
                || previous.StrokeStyle != _settings.StrokeStyle;
            if (!rebuild)
            {
                // Opacity and person-mask preferences never re-run cloud regexes,
                // rebuild a timeline, or measure an otherwise unchanged message.
                if (_sprites != null) _sprites.Opacity = _settings.Opacity;
                foreach (var visual in _visuals)
                {
                    if (visual.Element == null) continue;
                    visual.Element.Opacity = _settings.Opacity;
                    if (visual.StrokeHost != null) visual.StrokeHost.Opacity = _settings.Opacity;
                }
                return;
            }
            var retained = new List<Entry>();
            foreach (var visual in _visuals) retained.Add(visual.Entry);
            if (refilter) RebuildEntries();
            if (relayout) RebuildLayout();
            ClearVisuals();
            if (_sprites != null) _sprites.Opacity = _settings.Opacity;
            double seconds = CurrentSeconds();
            foreach (var entry in retained) if (entry.Allowed) TryShow(entry, seconds);
            // Enabling a category/rule immediately restores eligible messages
            // still within their current lifetime, including during a pause.
            int end = UpperBound(seconds);
            int first = Math.Max(LowerBound(Math.Max(0, seconds - 32)), end - MaximumDuePerFrame);
            int admitted = 0;
            for (int i = first; i < end && admitted < MaximumAdmissionsPerFrame; ++i)
                if (TryShow(_entries[i], seconds)) ++admitted;
            _nextEntry = UpperBound(seconds);
            Render(seconds, true);
            UpdateRendering();
        }

        /// <summary>Copies the timeline, discarding invalid or excessively large input.</summary>
        public void Load(IReadOnlyList<DanmakuItem> items)
        {
            if (_disposed) return;
            _sourceEntries.Clear();
            if (items != null)
            {
                int count = Math.Min(items.Count, MaximumEntries);
                for (int i = 0; i < count; i++)
                {
                    Entry entry = CopyEntry(items[i]);
                    if (entry != null) _sourceEntries.Add(entry);
                }
                _sourceEntries.Sort((left, right) => left.Seconds.CompareTo(right.Seconds));
            }
            RebuildEntries();
            ClearVisuals();
            // Loading a timeline must not move the video or unpause playback.
            double seconds = CurrentSeconds();
            _nextEntry = LowerBound(seconds);
            _lastRenderedSeconds = seconds;
            Render(seconds, true);
            UpdateRendering();
        }

        /// <summary>Synchronizes both running and paused playback with the player.</summary>
        public void Update(TimeSpan position, bool isPlaying, double playbackRate = 1)
        {
            if (_disposed) return;
            double seconds = Math.Max(0, position.TotalSeconds);
            if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return;
            if (playbackRate <= 0 || double.IsNaN(playbackRate) || double.IsInfinity(playbackRate)) playbackRate = 1;
            double expected = CurrentSeconds();
            double elapsed = _isPlaying ? _playbackClock.Elapsed.TotalSeconds : 0;
            double advance = seconds - _lastSampleSeconds;
            // The extrapolated drawing position stops when samples are late.
            // Use elapsed wall time to distinguish that delay from a real seek.
            double normalAdvance = elapsed * Math.Max(_playbackRate, playbackRate);
            bool seek = !_hasPosition || advance < -MaximumLeadSeconds || advance > normalAdvance + SeekThreshold;

            // MediaPlaybackSession.Position can repeat between samples. Resetting
            // the animation to that stale value pulls every message backwards.
            // Keep the rendered clock monotonic and correct small drift through
            // its rate; real seeks and pause/buffer transitions still lock to media.
            bool smooth = !seek && _isPlaying && isPlaying;
            bool rateChanged = Math.Abs(_playbackRate - playbackRate) > 0.001;
            _anchorSeconds = smooth
                ? Math.Max(Math.Max(_lastRenderedSeconds, expected), seconds - MaximumLeadSeconds * playbackRate)
                : seconds;
            _playbackRate = playbackRate;
            double drift = (seconds - _anchorSeconds) * 0.5 / playbackRate;
            _clockRate = smooth ? playbackRate * Math.Max(0.85, Math.Min(1.15, 1 + drift)) : playbackRate;
            _lastSampleSeconds = seconds;
            _isPlaying = isPlaying;
            _hasPosition = true;
            if (isPlaying) _playbackClock.Restart();
            else _playbackClock.Reset();

            if (seek)
            {
                ClearVisuals();
                // Start at the destination instead of replaying the skipped interval.
                _nextEntry = LowerBound(seconds);
            }

            if (!seek && (!smooth || rateChanged)) ResyncMotion(CurrentSeconds());
            Render(CurrentSeconds(), seek);
            UpdateRendering();
        }

        // Pause, resume, buffering and speed changes re-anchor every moving
        // message to the media clock; ordinary samples leave animations alone.
        private void ResyncMotion(double seconds)
        {
            foreach (var visual in _visuals)
            {
                if (visual.Mode != 1) continue;
                if (visual.Sprite != null)
                {
                    double at = ActualWidth - visual.Speed * (seconds - visual.Start);
                    visual.LastX = at;
                    _sprites.Stop(visual.Sprite, at);
                    if (_isPlaying) StartMotion(visual, at);
                    continue;
                }
                if (Motion == null) continue;
                StopMotion(visual);
                double x = ActualWidth - visual.Speed * (seconds - visual.Start);
                visual.Translation.X = x; visual.StrokeTranslation.X = x; visual.LastX = x;
                if (_isPlaying) StartMotion(visual, x);
            }
        }

        private void StartMotion(Visual visual, double x)
        {
            if (!_isPlaying || visual.Speed <= 0) return;
            double to = -visual.Width - 1;
            double seconds = (x - to) / visual.Speed;
            if (seconds <= 0) return;
            if (visual.Sprite != null)
            {
                // Media seconds at the playback rate become wall-clock seconds.
                try { _sprites.Move(visual.Sprite, x, to, seconds / Math.Max(0.05, _playbackRate)); visual.Animated = true; }
                catch (Exception) { visual.Animated = false; }
                return;
            }
            if (Motion == null) return;
            try
            {
                visual.MotionHandle = Motion.Start(visual.MotionHandle, visual.Translation, visual.StrokeTranslation, x, to, seconds, _playbackRate);
                visual.Animated = visual.MotionHandle != null;
            }
            catch (Exception) { visual.Animated = false; }
        }

        private static void StopMotion(Visual visual)
        {
            if (!visual.Animated || visual.Sprite != null) return;
            visual.Animated = false;
            try { Motion?.Stop(visual.MotionHandle); } catch (Exception) { }
        }

        /// <summary>Rewinds and stops the overlay without discarding its timeline.</summary>
        public void Reset()
        {
            if (_disposed) return;
            StopRendering();
            _playbackClock.Reset();
            _isPlaying = false;
            _hasPosition = false;
            _anchorSeconds = 0;
            _lastRenderedSeconds = 0;
            _lastSampleSeconds = 0;
            _playbackRate = 1;
            _clockRate = 1;
            _nextEntry = 0;
            ClearVisuals();
        }

        /// <summary>Adds a successfully posted message to this playback session.</summary>
        public void Add(DanmakuItem item)
        {
            if (_disposed || _sourceEntries.Count >= MaximumEntries) return;
            Entry entry = CopyEntry(item);
            if (entry == null) return;

            int sourceIndex = _sourceEntries.BinarySearch(entry, EntryTimeComparer.Instance);
            _sourceEntries.Insert(sourceIndex < 0 ? ~sourceIndex : sourceIndex, entry);
            if (!Allows(entry)) return;
            if (_settings.MergeDuplicates)
            {
                string key = DanmakuDuplicateTracker.Key(entry.Text);
                for (int i = LowerBound(Math.Max(0, entry.Seconds - 8)); i < _entries.Count && _entries[i].Seconds <= entry.Seconds + 8; ++i)
                    if (string.Equals(key, DanmakuDuplicateTracker.Key(_entries[i].Text), StringComparison.OrdinalIgnoreCase)) return;
            }
            entry.Allowed = true;

            int index = UpperBound(entry.Seconds);
            _entries.Insert(index, entry);
            double seconds = CurrentSeconds();
            bool alreadyDue = entry.Seconds <= seconds;
            if (index < _nextEntry || (index == _nextEntry && alreadyDue)) _nextEntry++;

            // Old timestamps remain in the timeline for a later seek, but should not
            // suddenly appear over the current frame.
            if (alreadyDue && seconds - entry.Seconds <= SeekThreshold &&
                ActualWidth > 0 && ActualHeight > 0 && Visibility == Visibility.Visible)
            {
                RemoveExpired(seconds);
                TryShow(entry, seconds);
            }
        }

        private void OnRendering(object sender, object args)
        {
            if (_disposed || !_isPlaying || !_isLoaded) return;
            if (Motion != null || _sprites != null)
            {
                if (_admissionClock.Elapsed.TotalSeconds < AdmissionIntervalSeconds) return;
                _admissionClock.Restart();
            }
            _workClock.Restart();
            Render(CurrentSeconds());
            double work = _workClock.Elapsed.TotalMilliseconds;
            _perf.Ticks++; _perf.WorkMilliseconds += work;
            if (work > _perf.MaxWorkMilliseconds) _perf.MaxWorkMilliseconds = work;
        }

        private double CurrentSeconds()
        {
            if (!_isPlaying) return _anchorSeconds;
            // If the UI/player stops publishing position, do not let comments
            // keep moving across a frozen video indefinitely.
            return Math.Max(_anchorSeconds, Math.Min(_lastSampleSeconds + MaximumLeadSeconds * _playbackRate,
                _anchorSeconds + _playbackClock.Elapsed.TotalSeconds * _clockRate));
        }

        private void Render(double seconds, bool force = false)
        {
            // Repeated paused/stalled timestamps need no transforms, allocations,
            // lane scans, or layout work. Explicit settings/load operations force it.
            if (!force && Math.Abs(seconds - _lastRenderedSeconds) < 0.0005) return;
            _lastRenderedSeconds = seconds;
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            if (Visibility != Visibility.Visible)
            {
                ClearVisuals();
                _nextEntry = UpperBound(seconds);
                return;
            }

            RemoveExpired(seconds);
            int processed = 0, admitted = 0;
            while (_nextEntry < _entries.Count && _entries[_nextEntry].Seconds <= seconds &&
                processed < MaximumDuePerFrame)
            {
                Entry entry = _entries[_nextEntry++];
                processed++;
                // Do not turn a stalled UI frame into a burst of stale comments.
                if (seconds - entry.Seconds <= SeekThreshold && admitted < MaximumAdmissionsPerFrame && TryShow(entry, seconds)) ++admitted;
            }
            if (_nextEntry < _entries.Count && _entries[_nextEntry].Seconds <= seconds)
                _nextEntry = UpperBound(seconds);

            for (int i = 0; i < _visuals.Count; i++)
            {
                Visual visual = _visuals[i];
                if (visual.Mode == 1 && !visual.Animated)
                {
                    double x = ActualWidth - visual.Speed * (seconds - visual.Start);
                    if (Math.Abs(x - visual.LastX) >= 0.25)
                    {
                        visual.LastX = x;
                        if (visual.Sprite != null) { _sprites.Stop(visual.Sprite, x); continue; }
                        visual.Translation.X = x;
                        if (visual.StrokeShown) visual.StrokeTranslation.X = x;
                    }
                }
            }
        }

        private void RemoveExpired(double seconds)
        {
            for (int i = _visuals.Count - 1; i >= 0; i--)
            {
                Visual visual = _visuals[i];
                if (seconds >= visual.End)
                {
                    StopMotion(visual);
                    if (visual.Sprite != null) _sprites.Remove(visual.Sprite);
                    else
                    {
                        Children.Remove(visual.Element);
                        if (visual.StrokeShown) Children.Remove(visual.StrokeHost);
                    }
                    _visuals.RemoveAt(i);
                    RecycleVisual(visual);
                }
            }
        }

        private bool TryShow(Entry entry, double seconds)
        {
            if (_visuals.Count >= _settings.DensityLimit) return false;
            foreach (var current in _visuals) if (ReferenceEquals(current.Entry, entry)) return false;
            double speed = Math.Max(100, ActualWidth / 8.5) * _settings.SpeedScale;
            double x = entry.Mode == 1 ? ActualWidth - speed * (seconds - entry.Seconds) : 0;
            int lane = FindLane(entry.Mode, x, seconds);
            // Do not allocate or measure text which cannot enter a safe lane.
            if (lane < 0) return false;
            double fontSize = _fontSize * entry.FontSize / 25.0, maxWidth = Math.Max(1, ActualWidth * 0.8);
            var sprites = entry.ContentParts.Count > 0 && RichContentFactory != null ? null : Sprites;
            if (sprites != null)
            {
                object sprite = null;
                double spriteWidth = 0;
                try { sprite = sprites.Create(entry.Text, fontSize, entry.Rgb, maxWidth, _lineHeight, _settings.StrokeStyle, out spriteWidth); }
                catch (Exception) { sprite = null; }
                if (sprite != null)
                {
                    spriteWidth = Math.Min(maxWidth, Math.Max(1, spriteWidth));
                    double spriteEnd = entry.Seconds + (entry.Mode == 1 ? (ActualWidth + spriteWidth) / speed : FixedLifetime / _settings.SpeedScale);
                    if (spriteEnd <= seconds) { sprites.Remove(sprite); return false; }
                    if (entry.Mode != 1) x = (ActualWidth - spriteWidth) / 2;
                    double top = Rows(entry.Mode)[lane];
                    sprites.Place(sprite, x, top, entry.Mode != 1);
                    var shown = new Visual { Sprite = sprite, Entry = entry, Mode = entry.Mode, Lane = lane, Y = top, Start = entry.Seconds,
                        End = spriteEnd, Width = spriteWidth, Speed = speed, LastX = x, FontSize = fontSize, MaxWidth = maxWidth };
                    _visuals.Add(shown);
                    _perf.Admitted++;
                    if (entry.Mode == 1) StartMotion(shown, x);
                    return true;
                }
            }
            Visual visual;
            if (_pool.Count > 0) visual = _pool.Pop();
            else
            {
                var translation = new TranslateTransform();
                visual = new Visual { TextElement = new TextBlock { FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
                    IsHitTestVisible = false, RenderTransform = translation }, Translation = translation };
                SetLeft(visual.TextElement, 0);
            }
            var block = visual.TextElement;
            block.Text = entry.Text;
            block.FontSize = fontSize;
            block.Foreground = ColorBrush(entry.Rgb);
            block.MaxWidth = maxWidth;
            block.Opacity = _settings.Opacity;
            FrameworkElement element = block;
            if (entry.ContentParts.Count > 0 && RichContentFactory != null)
            {
                try { element = RichContentFactory(entry.ContentParts, block.FontSize, block.MaxWidth, entry.Rgb) ?? block; }
                catch (Exception) { element = block; }
            }
            visual.Element = element;
            element.IsHitTestVisible = false; element.Opacity = _settings.Opacity; element.MaxWidth = block.MaxWidth;
            element.RenderTransform = visual.Translation;
            if (!ReferenceEquals(element, block)) SetLeft(element, 0);
            if (!ReferenceEquals(element, block) || entry.CachedFont != block.FontSize || entry.CachedMaximum != block.MaxWidth || entry.CachedWidth <= 0)
            {
                element.Measure(new Size(block.MaxWidth, _lineHeight));
                entry.CachedWidth = Math.Min(block.MaxWidth, Math.Max(1, element.DesiredSize.Width));
                entry.CachedFont = block.FontSize;
                entry.CachedMaximum = block.MaxWidth;
            }
            double width = entry.CachedWidth;
            double end = entry.Seconds + (entry.Mode == 1 ? (ActualWidth + width) / speed : FixedLifetime / _settings.SpeedScale);
            if (end <= seconds) { RecycleVisual(visual); return false; }
            if (entry.Mode != 1) x = (ActualWidth - width) / 2;
            double y = Rows(entry.Mode)[lane];
            visual.Translation.X = x;
            visual.StrokeTranslation.X = x;
            SetTop(element, y);
            // Fixed comments stay above scrolling comments regardless of arrival
            // order, including when a pooled TextBlock changes comment type.
            SetZIndex(element, entry.Mode == 1 ? 0 : 1);
            visual.StrokeShown = false;
            if (ReferenceEquals(element, block) && _settings.StrokeStyle != DanmakuStrokeStyle.None && StrokeRenderer != null)
            {
                try
                {
                    if (visual.StrokeHost == null) visual.StrokeHost = StrokeRenderer.Create(block);
                    StrokeRenderer.Apply(visual.StrokeHost, _settings.StrokeStyle);
                    visual.StrokeHost.Opacity = _settings.Opacity;
                    visual.StrokeHost.RenderTransform = visual.StrokeTranslation;
                    SetLeft(visual.StrokeHost, 0); SetTop(visual.StrokeHost, y);
                    SetZIndex(visual.StrokeHost, entry.Mode == 1 ? 0 : 1);
                    Children.Add(visual.StrokeHost);
                    visual.StrokeShown = true;
                }
                catch (Exception) { visual.StrokeShown = false; }
            }
            Children.Add(element);
            visual.Entry = entry; visual.Mode = entry.Mode; visual.Lane = lane; visual.Y = y;
            visual.Start = entry.Seconds; visual.End = end; visual.Width = width; visual.Speed = speed; visual.LastX = x;
            visual.FontSize = fontSize; visual.MaxWidth = maxWidth;
            _visuals.Add(visual);
            _perf.Admitted++;
            if (entry.Mode == 1) StartMotion(visual, x);
            return true;
        }

        private int FindLane(int mode, double newLeft, double seconds)
        {
            var rows = Rows(mode);
            double gap = _fontSize * 1.5;
            int leastOccupied = -1, leastCount = int.MaxValue;
            for (int lane = 0; lane < rows.Count; lane++)
            {
                bool available = true;
                int occupied = 0;
                for (int i = 0; i < _visuals.Count; i++)
                {
                    Visual existing = _visuals[i];
                    // Fixed and scrolling comments use independent collision
                    // planes. The top/bottom layer can overlap the moving layer.
                    if ((mode == 1) != (existing.Mode == 1)) continue;
                    if (Math.Abs(existing.Y - rows[lane]) >= _lineHeight - 0.01) continue;
                    ++occupied;
                    // Every scrolling message shares one speed, so a safe entrance
                    // gap remains safe for the message's entire visible lifetime.
                    double right = ActualWidth - existing.Speed * (seconds - existing.Start) + existing.Width;
                    if (mode != 1 || existing.Mode != 1 || right + gap > newLeft)
                    {
                        available = false;
                        if (_settings.PreventOverlap) break;
                    }
                }
                if (available) return lane;
                if (occupied < leastCount) { leastCount = occupied; leastOccupied = lane; }
            }
            return _settings.PreventOverlap ? -1 : leastOccupied;
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (_disposed) return;
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight)) };
            _sprites?.Resize(ActualWidth, ActualHeight);
            RebuildLayout();
            ClearVisuals();
            double seconds = CurrentSeconds();
            _nextEntry = LowerBound(seconds);
            Render(seconds, true);
        }

        private void RebuildLayout()
        {
            _fontSize = Math.Max(20, Math.Min(30, ActualHeight / 25)) * _settings.FontScale;
            _lineHeight = Math.Ceiling(_fontSize * 1.5);
            _scrollRows.Clear(); _topRows.Clear(); _bottomRows.Clear();
            var allowed = DanmakuLaneLayout.AllowedRows(ActualHeight, _lineHeight, _settings);
            int fixedCount = allowed.Count >= 5 ? Math.Min(3, allowed.Count / 5) : Math.Min(1, allowed.Count);
            if (_settings.ShowTop) for (int i = 0; i < fixedCount; ++i) _topRows.Add(allowed[i]);
            if (_settings.ShowBottom) for (int i = 0; i < fixedCount; ++i) _bottomRows.Add(allowed[allowed.Count - 1 - i]);
            // Use the entire configured area. Fixed rows do not reserve vertical
            // space in the scrolling layer; AllowedRows already bounds the work.
            if (_settings.ShowScrolling) _scrollRows.AddRange(allowed);
        }

        private List<double> Rows(int mode) => mode == 5 ? _topRows : mode == 4 ? _bottomRows : _scrollRows;

        private SolidColorBrush ColorBrush(int rgb)
        {
            SolidColorBrush brush;
            if (_brushes.TryGetValue(rgb, out brush)) return brush;
            brush = new SolidColorBrush(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            if (_brushes.Count < 256) _brushes[rgb] = brush;
            return brush;
        }

        private bool Allows(Entry entry) => (_settings.ShowColor || entry.Rgb == 0xFFFFFF) &&
            (entry.Mode == 1 ? _settings.ShowScrolling : entry.Mode == 5 ? _settings.ShowTop : _settings.ShowBottom) &&
            !_filter.Blocks(entry.Text, entry.SenderHash);

        private void RebuildEntries()
        {
            _entries.Clear();
            var duplicates = new DanmakuDuplicateTracker();
            foreach (var entry in _sourceEntries)
            {
                entry.Allowed = Allows(entry) && (!_settings.MergeDuplicates || duplicates.Accept(entry.Text, entry.Seconds));
                if (entry.Allowed) _entries.Add(entry);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs args)
        {
            _isLoaded = true;
            UpdateRendering();
        }

        private void OnUnloaded(object sender, RoutedEventArgs args)
        {
            _isLoaded = false;
            StopRendering();
            ClearVisuals();
        }

        private void UpdateRendering()
        {
            bool animate = !_disposed && _isPlaying && _isLoaded && Visibility == Visibility.Visible;
            if (animate && !_rendering)
            {
                CompositionTarget.Rendering += OnRendering;
                _rendering = true;
            }
            else if (!animate) StopRendering();
        }

        private void StopRendering()
        {
            if (!_rendering) return;
            CompositionTarget.Rendering -= OnRendering;
            _rendering = false;
        }

        private void ClearVisuals()
        {
            foreach (var visual in _visuals) StopMotion(visual);
            Children.Clear();
            _sprites?.Clear();
            foreach (var visual in _visuals) RecycleVisual(visual);
            _visuals.Clear();
        }
        private void RecycleVisual(Visual visual)
        {
            // Rich trees contain native image sources; retain only the plain
            // text shell in the bounded pool after the message leaves the screen.
            // Compositor messages own no XAML element; their surfaces were
            // released by the sprite layer.
            if (visual.Sprite != null) { visual.Sprite = null; return; }
            visual.Element = visual.TextElement;
            if (_pool.Count < 64) _pool.Push(visual);
        }

        private int LowerBound(double seconds)
        {
            int low = 0;
            int high = _entries.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (_entries[mid].Seconds < seconds) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        private int UpperBound(double seconds)
        {
            int low = 0;
            int high = _entries.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (_entries[mid].Seconds <= seconds) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        private static Entry CopyEntry(DanmakuItem item)
        {
            if (item == null || double.IsNaN(item.Time) || double.IsInfinity(item.Time) || item.Time < 0 ||
                string.IsNullOrWhiteSpace(item.Text)) return null;

            // Count Unicode text elements rather than splitting surrogate pairs or
            // combining sequences. A UTF-16 cap also bounds pathological input.
            var text = new StringBuilder();
            TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(item.Text);
            int count = 0;
            while (count < 120 && elements.MoveNext())
            {
                string element = elements.GetTextElement();
                if (text.Length + element.Length > 256) break;
                for (int i = 0; i < element.Length; i++)
                    text.Append(char.IsControl(element[i]) ? ' ' : element[i]);
                count++;
            }
            string value = text.ToString().Trim();
            if (value.Length == 0) return null;
            return new Entry
            {
                Seconds = item.Time,
                Text = value,
                Rgb = item.Color & 0xFFFFFF,
                FontSize = item.FontSize == 18 || item.FontSize == 36 ? item.FontSize : 25,
                Mode = item.Mode == 4 || item.Mode == 5 ? item.Mode : 1,
                SenderHash = item.SenderHash ?? "",
                ContentParts = CopyContentParts(item.ContentParts)
            };
        }
        private static IReadOnlyList<CommentContentPart> CopyContentParts(IReadOnlyList<CommentContentPart> parts)
        {
            if (parts == null || parts.Count == 0) return Array.Empty<CommentContentPart>();
            var copy = new List<CommentContentPart>(); int textBudget = 256, images = 0;
            for (int i = 0; i < parts.Count && i < 24 && textBudget > 0; i++)
            {
                var part = parts[i]; if (part == null) continue;
                string text = part.IsImage ? part.AltText : part.Text;
                text = text ?? ""; int length = Math.Min(text.Length, textBudget);
                if (length > 0 && char.IsHighSurrogate(text[length - 1])) --length;
                text = text.Substring(0, length); textBudget -= length;
                bool image = part.IsImage && ++images <= 8 && (part.ImageUrl?.Length ?? 0) <= 2048;
                copy.Add(new CommentContentPart { Text = text, AltText = text, ImageUrl = image ? part.ImageUrl : "", Width = part.Width, Height = part.Height });
            }
            return copy;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopRendering();
            _playbackClock.Reset();
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
            SizeChanged -= OnSizeChanged;
            ClearVisuals();
            _sprites?.Dispose(); _sprites = null;
            _entries.Clear();
            _sourceEntries.Clear(); _pool.Clear(); _brushes.Clear();
        }

        // Visible messages at their current positions (overlay coordinates),
        // for the screenshot, which redraws them over the decoded video frame.
        internal IReadOnlyList<DanmakuSnapshotItem> Snapshot()
        {
            var items = new List<DanmakuSnapshotItem>(_visuals.Count);
            double seconds = CurrentSeconds();
            foreach (var visual in _visuals)
            {
                if (visual.Entry == null || string.IsNullOrEmpty(visual.Entry.Text)) continue;
                // Positions follow media time, wherever the compositor or a
                // storyboard has moved the message on screen.
                double x = visual.Mode == 1 ? ActualWidth - visual.Speed * (seconds - visual.Start) : visual.LastX;
                items.Add(new DanmakuSnapshotItem
                {
                    Text = visual.Entry.Text, Rgb = visual.Entry.Rgb, FontSize = visual.FontSize,
                    X = x, Y = visual.Y, MaxWidth = visual.MaxWidth,
                    Fixed = visual.Mode != 1
                });
            }
            // Fixed comments are drawn above scrolling ones, as on screen.
            items.Sort((left, right) => left.Fixed.CompareTo(right.Fixed));
            return items;
        }

        private sealed class Entry
        {
            public double Seconds;
            public string Text;
            public int Rgb;
            public int FontSize;
            public int Mode;
            public string SenderHash;
            public IReadOnlyList<CommentContentPart> ContentParts;
            public bool Allowed;
            public double CachedWidth, CachedFont, CachedMaximum;
        }

        private sealed class EntryTimeComparer : IComparer<Entry>
        {
            public static readonly EntryTimeComparer Instance = new EntryTimeComparer();
            public int Compare(Entry left, Entry right) => left.Seconds.CompareTo(right.Seconds);
        }

        private sealed class Visual
        {
            public FrameworkElement Element;
            public TextBlock TextElement;
            public TranslateTransform Translation;
            // Optional edge (outline/shadow) drawn beneath a plain text comment.
            public FrameworkElement StrokeHost;
            public bool StrokeShown;
            public readonly TranslateTransform StrokeTranslation = new TranslateTransform();
            public int Mode;
            public int Lane;
            public double Start;
            public double End;
            public double Width;
            public double Speed;
            public double Y, LastX;
            public double FontSize, MaxWidth;
            public Entry Entry;
            // Compositor-drawn message (see IDanmakuSprites); null for XAML.
            public object Sprite;
            // Compositor animation state (see IDanmakuMotion).
            public object MotionHandle;
            public bool Animated;
        }
    }
}

namespace BiliXbox.Controls
{
    internal struct DanmakuSnapshotItem
    {
        public string Text;
        public int Rgb;
        public double FontSize, X, Y, MaxWidth;
        public bool Fixed;
    }

    // Draws a comment's outline or shadow on a separate element placed beneath
    // the text. Kept behind an interface so the overlay has no composition
    // dependency in offline tests.
    internal interface IDanmakuStrokeRenderer
    {
        FrameworkElement Create(TextBlock text);
        void Apply(FrameworkElement host, DanmakuStrokeStyle style);
    }

    // Moves a scrolling message's transforms off the UI thread. Start returns
    // a reusable handle (the previous one may be passed back in).
    internal struct DanmakuPerfSample
    {
        public int Ticks, Admitted, Visible;
        public double WorkMilliseconds, MaxWorkMilliseconds;
    }

    // Draws each plain-text message once into a GPU surface and moves it on
    // the compositor thread. Coordinates are overlay units; Move durations
    // are wall-clock seconds. Fixed messages are placed above scrolling ones.
    internal interface IDanmakuSprites : IDisposable
    {
        object Create(string text, double fontSize, int rgb, double maxWidth, double lineHeight,
            BiliXbox.Models.DanmakuStrokeStyle stroke, out double width);
        void Place(object sprite, double x, double y, bool fixedLayer);
        void Move(object sprite, double fromX, double toX, double seconds);
        // Stops any motion and shows the message at x.
        void Stop(object sprite, double x);
        void Remove(object sprite);
        void Clear();
        void Resize(double width, double height);
        double Opacity { set; }
    }

    internal interface IDanmakuMotion
    {
        object Start(object reuse, TranslateTransform primary, TranslateTransform secondary,
            double fromX, double toX, double seconds, double rate);
        void Stop(object handle);
    }
}
