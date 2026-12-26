namespace BiliXbox.Services
{
    using System.Collections.Generic;
    using System.IO;
    using System.Threading.Tasks;
    using System.Threading;
    using System;

    // Append-only byte window of one live fMP4 stream. The network producer
    // appends the init segment and then each live segment; the media pipeline
    // reads at its own position and waits here when it reaches the live edge.
    internal sealed class LiveFmp4Buffer
    {
        private sealed class Chunk
        {
            internal long Start;
            internal byte[] Data;
        }

        private readonly object _gate = new object();
        private readonly List<Chunk> _chunks = new List<Chunk>();
        private readonly long _retainBytes;
        private long _size, _droppedFrom;
        private TaskCompletionSource<bool> _changed = NewSignal();
        private bool _ended;
        private Exception _fault;

        internal LiveFmp4Buffer(long retainBytes)
        {
            if (retainBytes < 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(retainBytes));
            _retainBytes = retainBytes;
        }

        internal long Size { get { lock (_gate) return _size; } }
        internal long DroppedFrom { get { lock (_gate) return _droppedFrom; } }

        internal void Append(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            TaskCompletionSource<bool> wake;
            lock (_gate)
            {
                if (_ended || _fault != null) return;
                _chunks.Add(new Chunk { Start = _size, Data = data });
                _size += data.Length;
                while (_chunks.Count > 1 && _size - _droppedFrom > _retainBytes)
                {
                    _droppedFrom += _chunks[0].Data.Length;
                    _chunks.RemoveAt(0);
                }
                wake = _changed;
                _changed = NewSignal();
            }
            wake.TrySetResult(true);
        }

        internal void End()
        {
            TaskCompletionSource<bool> wake;
            lock (_gate)
            {
                if (_ended || _fault != null) return;
                _ended = true;
                wake = _changed;
                _changed = NewSignal();
            }
            wake.TrySetResult(true);
        }

        internal void Fault(Exception error)
        {
            if (error == null) return;
            TaskCompletionSource<bool> wake;
            lock (_gate)
            {
                if (_ended || _fault != null) return;
                _fault = error;
                wake = _changed;
                _changed = NewSignal();
            }
            wake.TrySetResult(true);
        }

        // Copies up to count bytes at the absolute position, waiting for the
        // producer when the reader has caught up. Returns 0 only at the end of
        // an ended stream; a faulted stream throws to fail the player.
        internal async Task<int> ReadAsync(long position, byte[] destination, int offset, int count, CancellationToken token)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (position < _droppedFrom) throw new IOException("直播数据已超过可回读范围。");
                    if (_fault != null) throw new IOException(_fault.Message, _fault);
                    int copied = CopyLocked(position, destination, offset, count);
                    if (copied > 0) return copied;
                    if (_ended) return 0;
                    changed = _changed.Task;
                }
                await WaitAsync(changed, token).ConfigureAwait(false);
            }
        }

        private int CopyLocked(long position, byte[] destination, int offset, int count)
        {
            if (count <= 0 || position >= _size) return 0;
            int copied = 0;
            int index = FindChunkLocked(position);
            while (copied < count && index < _chunks.Count)
            {
                var chunk = _chunks[index++];
                long from = Math.Max(position, chunk.Start) - chunk.Start;
                int available = (int)Math.Min((long)chunk.Data.Length - from, count - copied);
                if (available <= 0) continue;
                Buffer.BlockCopy(chunk.Data, (int)from, destination, offset + copied, available);
                copied += available;
                position += available;
            }
            return copied;
        }

        private int FindChunkLocked(long position)
        {
            int low = 0, high = _chunks.Count - 1;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (_chunks[middle].Start + _chunks[middle].Data.Length <= position) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        private static async Task WaitAsync(Task changed, CancellationToken token)
        {
            if (changed.IsCompleted || !token.CanBeCanceled)
            {
                await changed.ConfigureAwait(false);
                return;
            }
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => canceled.TrySetResult(true)))
            {
                if (await Task.WhenAny(changed, canceled.Task).ConfigureAwait(false) != changed)
                    token.ThrowIfCancellationRequested();
            }
        }

        private static TaskCompletionSource<bool> NewSignal()
            => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
