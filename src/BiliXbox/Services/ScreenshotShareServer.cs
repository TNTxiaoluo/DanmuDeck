using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;

namespace BiliXbox.Services
{
    // A one-file HTTP server for the screenshot dialog: a phone on the same
    // LAN scans the QR code and downloads the PNG. It runs only while the
    // dialog is open and answers a single random path; everything else is 404.
    internal sealed class ScreenshotShareServer : IDisposable
    {
        private readonly byte[] _png;
        private readonly string _path;
        private readonly string _fileName;
        private StreamSocketListener _listener;

        private ScreenshotShareServer(byte[] png, string fileName)
        {
            _png = png;
            _fileName = fileName;
            var token = new byte[12];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(token);
            _path = "/" + string.Concat(token.Select(b => b.ToString("x2", CultureInfo.InvariantCulture))) + ".png";
        }

        internal string Url { get; private set; }

        // Returns null when the console has no LAN IPv4 address or the port
        // cannot be opened; the dialog then shows the screenshot without a QR.
        internal static async Task<ScreenshotShareServer> StartAsync(byte[] png, string fileName)
        {
            string address = LanAddress();
            if (address == null) { PlaybackDiagnosticsLog.Record("screenshot-share no-lan-address"); return null; }
            var server = new ScreenshotShareServer(png, fileName);
            try
            {
                var listener = new StreamSocketListener();
                listener.Control.KeepAlive = false;
                listener.ConnectionReceived += server.OnConnection;
                await listener.BindServiceNameAsync("");
                server._listener = listener;
                server.Url = "http://" + address + ":" + listener.Information.LocalPort + server._path;
                PlaybackDiagnosticsLog.Record("screenshot-share listening port=" + listener.Information.LocalPort);
                return server;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("screenshot-share start-failed hresult=" + ex.HResult.ToString("X8"));
                server.Dispose();
                return null;
            }
        }

        // The IPv4 address of the adapter that carries the internet connection,
        // else any private IPv4 address.
        private static string LanAddress()
        {
            try
            {
                var adapter = NetworkInformation.GetInternetConnectionProfile()?.NetworkAdapter?.NetworkAdapterId;
                var candidates = NetworkInformation.GetHostNames()
                    .Where(host => host.Type == HostNameType.Ipv4 && host.IPInformation?.NetworkAdapter != null).ToList();
                var preferred = candidates.FirstOrDefault(host => adapter.HasValue && host.IPInformation.NetworkAdapter.NetworkAdapterId == adapter.Value)
                    ?? candidates.FirstOrDefault(host => IsPrivate(host.CanonicalName));
                return preferred?.CanonicalName;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        private static bool IsPrivate(string address)
            => address.StartsWith("10.", StringComparison.Ordinal) || address.StartsWith("192.168.", StringComparison.Ordinal)
               || (address.StartsWith("172.", StringComparison.Ordinal) && int.TryParse(address.Split('.')[1], out int second) && second >= 16 && second <= 31);

        private async void OnConnection(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            var socket = args.Socket;
            try
            {
                string requestLine;
                using (var input = socket.InputStream.AsStreamForRead())
                {
                    requestLine = await ReadHeadAsync(input);
                    var parts = (requestLine ?? "").Split(' ');
                    bool head = parts.Length >= 2 && parts[0] == "HEAD";
                    bool match = parts.Length >= 2 && (parts[0] == "GET" || head) && parts[1] == _path;
                    using (var output = socket.OutputStream.AsStreamForWrite())
                    {
                        string header = match
                            ? "HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: " + _png.Length.ToString(CultureInfo.InvariantCulture)
                              + "\r\nContent-Disposition: inline; filename=\"" + _fileName + "\"\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"
                            : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        var bytes = Encoding.ASCII.GetBytes(header);
                        await output.WriteAsync(bytes, 0, bytes.Length);
                        if (match && !head) await output.WriteAsync(_png, 0, _png.Length);
                        await output.FlushAsync();
                    }
                }
                PlaybackDiagnosticsLog.Record("screenshot-share request from=" + socket.Information.RemoteAddress?.DisplayName
                    + " served=" + (requestLine?.Contains(_path) == true));
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("screenshot-share request-failed hresult=" + ex.HResult.ToString("X8"));
            }
            finally { socket.Dispose(); }
        }

        // Reads the request head (up to the blank line, 8 KB at most) and
        // returns its first line.
        private static async Task<string> ReadHeadAsync(Stream input)
        {
            var head = new StringBuilder();
            var buffer = new byte[1024];
            while (head.Length < 8192)
            {
                int read = await input.ReadAsync(buffer, 0, buffer.Length);
                if (read <= 0) break;
                head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                if (head.ToString().Contains("\r\n\r\n")) break;
            }
            string text = head.ToString();
            int end = text.IndexOf("\r\n", StringComparison.Ordinal);
            return end >= 0 ? text.Substring(0, end) : text;
        }

        public void Dispose()
        {
            var listener = _listener;
            _listener = null;
            if (listener == null) return;
            listener.ConnectionReceived -= OnConnection;
            listener.Dispose();
            PlaybackDiagnosticsLog.Record("screenshot-share stopped");
        }
    }
}
