namespace BiliXbox.Services
{
    using System.IO;
    using System.Runtime.InteropServices.WindowsRuntime;
    using System.Threading.Tasks;
    using System.Threading;
    using System;
    using Windows.Foundation;
    using Windows.Storage.Streams;
    using Windows.Web.Http.Filters;
    using Windows.Web.Http;

    // Live HDR rooms have to reach the native MP4 pipeline as fragmented MP4,
    // like HDR10 VOD: Xbox rejects HEVC Main10 through AdaptiveMediaSource and
    // through FFmpegInteropX's MediaStreamSource. This stream turns the room's
    // HLS fMP4 variant into one growing MP4 byte stream (init segment, then
    // each live moof/mdat segment in order) for MediaSource.CreateFromStream.
    public sealed class LiveFmp4Stream : IRandomAccessStream
    {
        private const long RetainBytes = 64L * 1024 * 1024;
        // The native MP4 source captures the stream length when it opens and
        // stops at that byte count, so a stream whose Size grows with each
        // segment pauses after the first buffered fragments. The stream
        // therefore advertises one fixed large length for the whole session;
        // reads past the appended bytes still wait at the live edge in the
        // buffer, so the pipeline keeps consuming fragments as they arrive.
        private const ulong AdvertisedSize = 1UL << 40;
        private readonly Producer _producer;
        private readonly SemaphoreSlim _readGate = new SemaphoreSlim(1, 1);
        private readonly object _gate = new object();
        private byte[] _scratch = new byte[64 * 1024];
        private long _position;
        private bool _disposed;

        private LiveFmp4Stream(Producer producer, long position)
        {
            _producer = producer;
            _position = position;
            producer.AddReference();
        }

        // Opens the room's HLS fMP4 variant: resolves the media playlist,
        // appends the init segment and the newest few segments, then keeps
        // appending as the live playlist advances.
        public static async Task<LiveFmp4Stream> OpenAsync(Uri playlistUri, long roomId, CancellationToken token)
        {
            if (playlistUri == null) throw new ArgumentNullException(nameof(playlistUri));
            if (!playlistUri.IsAbsoluteUri || playlistUri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("直播地址必须使用 HTTPS。", nameof(playlistUri));
            var producer = new Producer(roomId, token);
            var stream = new LiveFmp4Stream(producer, 0);
            try
            {
                await producer.OpenAsync(playlistUri).ConfigureAwait(false);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public bool CanRead { get { lock (_gate) return !_disposed; } }
        public bool CanWrite { get { return false; } }

        public ulong Size
        {
            get { return AdvertisedSize; }
            set { throw new NotSupportedException("直播流为只读。"); }
        }

        // Bytes actually appended so far, for diagnostics and seek bounds.
        internal long BufferedBytes { get { return _producer.Buffer.Size; } }

        public ulong Position
        {
            get { lock (_gate) { ThrowIfDisposed(); return (ulong)Math.Max(0, _position); } }
        }

        public void Seek(ulong position)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                ulong end = (ulong)Math.Max(0, _producer.Buffer.Size);
                _position = (long)Math.Min(position, end);
            }
        }

        public IRandomAccessStream CloneStream()
        {
            return CreateView(0);
        }

        public IInputStream GetInputStreamAt(ulong position)
        {
            return CreateView((long)Math.Min(position, (ulong)Math.Max(0, _producer.Buffer.Size)));
        }

        private LiveFmp4Stream CreateView(long position)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return new LiveFmp4Stream(_producer, position);
            }
        }

        public IOutputStream GetOutputStreamAt(ulong position)
        {
            throw new NotSupportedException("直播流为只读。");
        }

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (count > buffer.Capacity) throw new ArgumentOutOfRangeException(nameof(count));

            return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _producer.Lifetime))
                {
                    await _readGate.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        buffer.Length = 0;
                        if (count == 0) return buffer;
                        long position;
                        lock (_gate) { ThrowIfDisposed(); position = _position; }
                        int want = (int)Math.Min(count, 8u * 1024u * 1024u);
                        if (_scratch.Length < want) _scratch = new byte[want];
                        int read = await _producer.Buffer.ReadAsync(position, _scratch, 0, want, linked.Token).ConfigureAwait(false);
                        if (read <= 0) { buffer.Length = 0; return buffer; }
                        // A caller that did not ask for partial results gets the
                        // requested bytes, waiting for the live edge if needed.
                        if ((options & InputStreamOptions.Partial) == 0)
                        {
                            while (read < want)
                            {
                                int more = await _producer.Buffer.ReadAsync(position + read, _scratch, read, want - read, linked.Token).ConfigureAwait(false);
                                if (more <= 0) break;
                                read += more;
                            }
                        }
                        _scratch.CopyTo(0, buffer, 0, read);
                        buffer.Length = (uint)read;
                        progress.Report((uint)read);
                        lock (_gate) { ThrowIfDisposed(); _position = position + read; }
                        return buffer;
                    }
                    finally { _readGate.Release(); }
                }
            });
        }

        public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer)
        {
            throw new NotSupportedException("直播流为只读。");
        }

        public IAsyncOperation<bool> FlushAsync()
        {
            lock (_gate) ThrowIfDisposed();
            return AsyncInfo.Run<bool>(ct => Task.FromResult(true));
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(LiveFmp4Stream));
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _producer.Release();
        }

        private static void Report(string line)
        {
            try { PlaybackDiagnosticsLog.Record(line); }
            catch (Exception) { /* Native telemetry must not interrupt live playback. */ }
        }

        // Owns the HTTP client, the segment loop and the lifetime shared by all
        // reader views (Media Foundation may clone the stream for seeking).
        private sealed class Producer
        {
            private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
            private static readonly TimeSpan OpenBudget = TimeSpan.FromSeconds(10);
            private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(800);
            private const int InitialSegments = 3;
            private const int MaxConsecutiveFailures = 6;
            private const long MaxPayloadBytes = 16L * 1024 * 1024;

            private readonly LiveFmp4Buffer _buffer = new LiveFmp4Buffer(RetainBytes);
            private readonly LiveFmp4Timeline _timeline = new LiveFmp4Timeline();
            private readonly LiveFmp4InbandPatcher _inband = new LiveFmp4InbandPatcher();
            private readonly HttpBaseProtocolFilter _filter;
            private readonly HttpClient _http;
            private readonly CancellationTokenSource _lifetime;
            internal readonly CancellationToken Lifetime;
            private int _references, _started, _transportDisposed;
            private Uri _playlistUri, _mediaUri, _mapUri;
            private long _nextSequence = -1;

            internal Producer(long roomId, CancellationToken token)
            {
                _filter = new HttpBaseProtocolFilter { AutomaticDecompression = false };
                _filter.CacheControl.ReadBehavior = HttpCacheReadBehavior.NoCache;
                _filter.CacheControl.WriteBehavior = HttpCacheWriteBehavior.NoCache;
                _http = new HttpClient(_filter);
                _http.DefaultRequestHeaders.Referer = new Uri("https://live.bilibili.com/" + roomId);
                _http.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", BilibiliClient.UserAgent);
                _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                Lifetime = _lifetime.Token;
            }

            internal LiveFmp4Buffer Buffer { get { return _buffer; } }

            internal void AddReference() { Interlocked.Increment(ref _references); }

            internal void Release()
            {
                if (Interlocked.Decrement(ref _references) != 0) return;
                try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
                // The loop disposes the transport when it exits; an open that
                // never started the loop has to release it here.
                if (Volatile.Read(ref _started) == 0) DisposeTransport();
            }

            internal async Task OpenAsync(Uri playlistUri)
            {
                _playlistUri = playlistUri;
                using (var open = CancellationTokenSource.CreateLinkedTokenSource(Lifetime))
                {
                    open.CancelAfter(OpenBudget);
                    try
                    {
                        await RefreshAsync(open.Token).ConfigureAwait(false);
                        if (_buffer.Size == 0) throw new InvalidOperationException("直播 HLS 列表未包含可播放的 HDR 分片。");
                    }
                    catch (OperationCanceledException) when (!Lifetime.IsCancellationRequested)
                    { throw new TimeoutException("连接 HDR 直播流超时，请稍后重试。"); }
                }
                Interlocked.Exchange(ref _started, 1);
                _ = Task.Run(() => RunAsync(Lifetime));
            }

            private async Task RunAsync(CancellationToken token)
            {
                int failures = 0;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(PollInterval, token).ConfigureAwait(false);
                        try
                        {
                            await RefreshAsync(token).ConfigureAwait(false);
                            failures = 0;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                        catch (Exception ex) when (!(ex is OutOfMemoryException))
                        {
                            ++failures;
                            Report("live-fmp4-refresh-failed count=" + failures + " hresult=" + ex.HResult.ToString("X8"));
                            if (failures < MaxConsecutiveFailures) continue;
                            Report("live-fmp4-fault failures=" + failures + " hresult=" + ex.HResult.ToString("X8"));
                            _buffer.Fault(new IOException("直播 HDR 数据连续 " + failures + " 次未能更新。", ex));
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _buffer.Fault(ex); }
                finally { DisposeTransport(); }
            }

            private async Task RefreshAsync(CancellationToken token)
            {
                string text = await FetchTextAsync(_mediaUri ?? _playlistUri, token).ConfigureAwait(false);
                if (_mediaUri == null)
                {
                    Uri variant = LiveHlsPlaylistParser.FindVariant(text, _playlistUri);
                    _mediaUri = variant ?? _playlistUri;
                    if (variant != null) text = await FetchTextAsync(_mediaUri, token).ConfigureAwait(false);
                }
                var playlist = LiveHlsPlaylistParser.ParseMedia(text, _mediaUri);
                if (playlist == null) throw new IOException("直播 HLS 列表无法解析。");
                if (playlist.MapUri != null)
                {
                    if (_mapUri == null)
                    {
                        byte[] init = await FetchBytesAsync(playlist.MapUri, token).ConfigureAwait(false);
                        if (init == null || init.Length == 0) throw new IOException("直播 HDR 初始化分段为空。");
                        string patchNote;
                        byte[] patched = LiveFmp4InitPatcher.Patch(init, out patchNote);
                        bool changed = patched != null && !ReferenceEquals(patched, init);
                        if (changed) init = patched;
                        _mapUri = playlist.MapUri;
                        _buffer.Append(init);
                        Report("live-fmp4-init bytes=" + init.Length + " host=" + playlist.MapUri.Host);
                        if (patchNote.Length > 0) Report("live-fmp4-init-patch changed=" + changed + " " + patchNote);
                    }
                    else if (!string.Equals(playlist.MapUri.AbsoluteUri, _mapUri.AbsoluteUri, StringComparison.Ordinal))
                        Report("live-fmp4-map-changed host=" + playlist.MapUri.Host);
                }
                int count = playlist.Segments.Count;
                if (count == 0)
                {
                    if (playlist.Ended) { Report("live-fmp4-ended size=" + _buffer.Size); _buffer.End(); }
                    return;
                }
                long first = playlist.MediaSequence, last = first + count - 1;
                if (_nextSequence < 0)
                {
                    int start = Math.Max(0, count - InitialSegments);
                    _nextSequence = first + start;
                }
                if (_nextSequence < first)
                {
                    Report("live-fmp4-skip from=" + _nextSequence + " first=" + first);
                    _nextSequence = first;
                }
                for (long sequence = _nextSequence; sequence <= last; ++sequence)
                {
                    Uri segment = playlist.Segments[(int)(sequence - first)];
                    byte[] bytes = await FetchBytesAsync(segment, token).ConfigureAwait(false);
                    if (bytes == null || bytes.Length == 0) throw new IOException("直播 HDR 分段为空。");
                    string timelineNote;
                    bytes = _timeline.Rebase(bytes, out timelineNote);
                    string inbandNote;
                    bytes = _inband.Patch(bytes, out inbandNote);
                    _buffer.Append(bytes);
                    _nextSequence = sequence + 1;
                    Report("live-fmp4-append seq=" + sequence + " bytes=" + bytes.Length + " size=" + _buffer.Size);
                    if (timelineNote.Length > 0) Report("live-fmp4-timeline " + timelineNote);
                    if (inbandNote.Length > 0) Report("live-fmp4-inband " + inbandNote);
                }
                if (playlist.Ended && _nextSequence > last)
                {
                    Report("live-fmp4-ended size=" + _buffer.Size);
                    _buffer.End();
                }
            }

            private async Task<string> FetchTextAsync(Uri uri, CancellationToken token)
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    timeout.CancelAfter(RequestTimeout);
                    using (var response = await _http.SendRequestAsync(request, HttpCompletionOption.ResponseHeadersRead).AsTask(timeout.Token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                            throw new IOException("直播 HLS 请求失败（HTTP " + (int)response.StatusCode + "）。");
                        return await response.Content.ReadAsStringAsync().AsTask(timeout.Token).ConfigureAwait(false);
                    }
                }
            }

            private async Task<byte[]> FetchBytesAsync(Uri uri, CancellationToken token)
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    timeout.CancelAfter(RequestTimeout);
                    using (var response = await _http.SendRequestAsync(request, HttpCompletionOption.ResponseHeadersRead).AsTask(timeout.Token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                            throw new IOException("直播分段请求失败（HTTP " + (int)response.StatusCode + "）。");
                        ulong? declared = response.Content.Headers.ContentLength;
                        if (declared.HasValue && declared.Value > (ulong)MaxPayloadBytes) throw new IOException("直播分段大小异常。");
                        var buffer = await response.Content.ReadAsBufferAsync().AsTask(timeout.Token).ConfigureAwait(false);
                        if (buffer == null) return null;
                        if (buffer.Length > (uint)MaxPayloadBytes) throw new IOException("直播分段大小异常。");
                        return buffer.ToArray();
                    }
                }
            }

            private void DisposeTransport()
            {
                if (Interlocked.Exchange(ref _transportDisposed, 1) != 0) return;
                try { _http.Dispose(); } catch (Exception) { }
                try { _filter.Dispose(); } catch (Exception) { }
            }
        }
    }
}
