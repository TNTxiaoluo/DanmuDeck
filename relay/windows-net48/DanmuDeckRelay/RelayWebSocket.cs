using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DanmuDeck.Relay
{
    // Minimal RFC 6455 server-side websocket over an already-upgraded NetworkStream.
    // .NET Framework 4.8 has System.Net.WebSockets.WebSocket as an abstract base
    // (ClientWebSocket only), but no WebSocket.CreateFromStream / server factory —
    // that API arrived in .NET Core 2.1. Subclassing the BCL type keeps Peer and
    // RelayServer source identical to the net9.0 build: State, SendAsync,
    // ReceiveAsync and Abort are the only members they touch.
    //
    // Frame handling mirrors relay/web/lib/ws-server.js so all three relays
    // (Android, Windows/.NET, Web) accept the same console client.
    internal sealed class RelayWebSocket : WebSocket
    {
        private const int MaxFrame = 4 * 1024 * 1024;

        private readonly Stream _stream;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly byte[] _readHeader = new byte[2];
        private WebSocketState _state = WebSocketState.Open;
        private bool _disposed;
        // A single data frame may exceed the caller's receive buffer. Keep the
        // unread tail here so successive ReceiveAsync calls drain it and report
        // EndOfMessage=false until the frame's FIN is actually consumed.
        private byte[] _pending;
        private int _pendingOffset;
        private int _pendingOpcode = -1;

        internal RelayWebSocket(Stream stream)
        {
            _stream = stream;
        }

        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string CloseStatusDescription => null;
        public override string SubProtocol => null;

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            try { _stream.Dispose(); } catch (Exception) { }
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
        {
            return CloseCoreAsync(closeStatus, statusDescription);
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
        {
            return CloseCoreAsync(closeStatus, statusDescription);
        }

        private async Task CloseCoreAsync(WebSocketCloseStatus closeStatus, string statusDescription)
        {
            if (_state != WebSocketState.Open) return;
            try
            {
                int code = (int)closeStatus;
                var body = new byte[2 + Encoding.UTF8.GetByteCount(statusDescription ?? "")];
                body[0] = (byte)(code >> 8);
                body[1] = (byte)code;
                if (body.Length > 2) Encoding.UTF8.GetBytes(statusDescription, 0, statusDescription.Length, body, 2);
                await WriteFrameAsync(0x8, body, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { }
            _state = WebSocketState.Closed;
            try { _stream.Dispose(); } catch (Exception) { }
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_state != WebSocketState.Open) throw new WebSocketException("websocket not open");
            cancellationToken.ThrowIfCancellationRequested();

            // Drain a partially consumed data frame first.
            if (_pending != null)
            {
                int available = _pending.Length - _pendingOffset;
                int take = Math.Min(available, buffer.Count);
                Array.Copy(_pending, _pendingOffset, buffer.Array, buffer.Offset, take);
                _pendingOffset += take;
                bool last = _pendingOffset >= _pending.Length;
                if (last) _pending = null;
                var pendingType = _pendingOpcode == 0x2 ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
                return new WebSocketReceiveResult(take, pendingType, last);
            }

            // Read exactly 2 header bytes.
            if (!await ReadExactAsync(_readHeader, 0, 2, cancellationToken).ConfigureAwait(false))
                throw new WebSocketException("unexpected end of stream");
            bool fin = (_readHeader[0] & 0x80) != 0;
            int opcode = _readHeader[0] & 0x0f;
            bool masked = (_readHeader[1] & 0x80) != 0;
            long length = _readHeader[1] & 0x7f;
            if (length == 126)
            {
                var ext = new byte[2];
                if (!await ReadExactAsync(ext, 0, 2, cancellationToken).ConfigureAwait(false)) throw new WebSocketException("bad length");
                length = (ext[0] << 8) | ext[1];
            }
            else if (length == 127)
            {
                var ext = new byte[8];
                if (!await ReadExactAsync(ext, 0, 8, cancellationToken).ConfigureAwait(false)) throw new WebSocketException("bad length");
                long high = 0;
                for (int i = 0; i < 4; i++) high = (high << 8) | ext[i];
                if (high != 0 || length > MaxFrame) throw new WebSocketException("frame too large");
                length = 0;
                for (int i = 4; i < 8; i++) length = (length << 8) | ext[i];
            }
            if (length > MaxFrame) throw new WebSocketException("frame too large");
            byte[] mask = null;
            if (masked)
            {
                mask = new byte[4];
                if (!await ReadExactAsync(mask, 0, 4, cancellationToken).ConfigureAwait(false)) throw new WebSocketException("bad mask");
            }

            // Control frames must be small and unfragmented.
            bool control = opcode >= 0x8;
            if (control && (!fin || length > 125)) throw new WebSocketException("bad control frame");

            int count = (int)length;

            // Control frames must fit the buffer; data frames may be larger —
            // read the whole payload into _pending and hand it out in slices.
            byte[] target;
            int targetOffset;
            if (!control && count > buffer.Count)
            {
                target = new byte[count];
                targetOffset = 0;
            }
            else
            {
                if (count > buffer.Count) throw new WebSocketException("control frame too large");
                target = buffer.Array;
                targetOffset = buffer.Offset;
            }
            if (count > 0 && !await ReadExactAsync(target, targetOffset, count, cancellationToken).ConfigureAwait(false))
                throw new WebSocketException("unexpected end of payload");
            if (masked)
                for (int i = 0; i < count; i++) target[targetOffset + i] ^= mask[i & 3];

            if (!control && count > buffer.Count)
            {
                _pending = target;
                _pendingOffset = 0;
                _pendingOpcode = opcode;
                int take = Math.Min(count, buffer.Count);
                Array.Copy(target, 0, buffer.Array, buffer.Offset, take);
                _pendingOffset = take;
                var slicedType = opcode == 0x2 ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
                return new WebSocketReceiveResult(take, slicedType, false);
            }

            if (opcode == 0x9) // ping -> pong, then hand an empty text frame back to the loop
            {
                await WriteFrameAsync(0xa, buffer.Array, buffer.Offset, count, CancellationToken.None).ConfigureAwait(false);
                return new WebSocketReceiveResult(0, WebSocketMessageType.Text, true);
            }
            if (opcode == 0xa) // pong -> swallow
                return new WebSocketReceiveResult(0, WebSocketMessageType.Text, true);
            if (opcode == 0x8) // close -> echo and close
            {
                _state = WebSocketState.CloseReceived;
                try { await WriteFrameAsync(0x8, buffer.Array, buffer.Offset, Math.Min(count, 2), CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                _state = WebSocketState.Closed;
                try { _stream.Dispose(); } catch (Exception) { }
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }
            if (opcode == 0x0) // continuation
                return new WebSocketReceiveResult(count, WebSocketMessageType.Text, fin);
            if (opcode == 0x1) // text
                return new WebSocketReceiveResult(count, WebSocketMessageType.Text, fin);
            if (opcode == 0x2) // binary — protocol only uses text; still surface it and let caller skip
                return new WebSocketReceiveResult(count, WebSocketMessageType.Binary, fin);

            throw new WebSocketException("unsupported opcode " + opcode);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            int opcode = messageType == WebSocketMessageType.Binary ? 0x2 : 0x1;
            return SendWithLockAsync(opcode, buffer.Array, buffer.Offset, buffer.Count, cancellationToken);
        }

        // Convenience overload used by Peer.Send (which passes byte[]). Not part of
        // the abstract WebSocket contract; kept separate to avoid an invalid override.
        internal Task SendAsync(byte[] buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            int opcode = messageType == WebSocketMessageType.Binary ? 0x2 : 0x1;
            return SendWithLockAsync(opcode, buffer, 0, buffer.Length, cancellationToken);
        }

        private async Task SendWithLockAsync(int opcode, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await WriteFrameAsync(opcode, buffer, offset, count, cancellationToken).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }

        private async Task WriteFrameAsync(int opcode, byte[] payload, int offset, int count, CancellationToken token)
        {
            if (_state != WebSocketState.Open && opcode != 0x8) return;
            var header = new byte[10];
            int h = 0;
            header[h++] = (byte)(0x80 | opcode); // FIN + opcode
            if (count < 126)
                header[h++] = (byte)count;
            else if (count <= 0xffff)
            {
                header[h++] = 126;
                header[h++] = (byte)(count >> 8);
                header[h++] = (byte)count;
            }
            else
            {
                header[h++] = 127;
                for (int i = 7; i >= 0; i--) header[h++] = (byte)((long)count >> (i * 8));
            }
            // Server frames are never masked (RFC 6455 §5.1).
            await _stream.WriteAsync(header, 0, h, token).ConfigureAwait(false);
            if (count > 0) await _stream.WriteAsync(payload, offset, count, token).ConfigureAwait(false);
            await _stream.FlushAsync(token).ConfigureAwait(false);
        }

        private async Task WriteFrameAsync(int opcode, byte[] payload, CancellationToken token)
        {
            await WriteFrameAsync(opcode, payload, 0, payload.Length, token).ConfigureAwait(false);
        }

        private async Task<bool> ReadExactAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            int read = 0;
            while (read < count)
            {
                token.ThrowIfCancellationRequested();
                int n = await _stream.ReadAsync(buffer, offset + read, count - read, token).ConfigureAwait(false);
                if (n == 0) return false;
                read += n;
            }
            return true;
        }

        // net48's WebSocket declares Dispose() itself as abstract, rather than
        // following the IDisposable Dispose(bool) protected pattern.
        public override void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _stream.Dispose(); } catch (Exception) { }
            try { _sendLock.Dispose(); } catch (Exception) { }
            if (_state == WebSocketState.Open) _state = WebSocketState.Closed;
        }
    }
}
