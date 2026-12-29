using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NLog;

namespace PatreonDownloader.Implementation
{
    /// <summary>
    /// Minimal HTTP proxy listening on the loopback interface. The built-in browser is pointed at it so that all of its
    /// connections are opened by this process. The browser and the downloader then always use the same network route,
    /// which is required because Patreon rejects requests if the cookies were issued to a different address
    /// (for example when only one of the executables is excluded from a VPN).
    /// </summary>
    public sealed class LocalBrowserProxy : IDisposable
    {
        private const int MaxHeaderSize = 64 * 1024;
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

        private readonly Logger _logger = LogManager.GetCurrentClassLogger();
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();

        /// <summary>
        /// Address of the proxy in the format accepted by the browser
        /// </summary>
        public string Address { get; }

        /// <summary>
        /// Start the proxy on a free port
        /// </summary>
        public LocalBrowserProxy()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _logger.Debug($"Browser proxy is listening on {Address}");

            _ = AcceptClients(_cancellationTokenSource.Token);
        }

        private async Task AcceptClients(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    Socket client = await _listener.AcceptSocketAsync(cancellationToken);
                    _ = HandleClient(client, cancellationToken);
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested)
                {
                    _logger.Trace($"Browser proxy stopped: {ex.Message}");
                }
                catch (SocketException ex)
                {
                    _logger.Debug($"Browser proxy failed to accept a connection: {ex.Message}");
                }
            }
        }

        private async Task HandleClient(Socket client, CancellationToken cancellationToken)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    using NetworkStream clientStream = new NetworkStream(client);

                    (string header, byte[] remainder) = await ReadHeader(clientStream, cancellationToken);
                    if (header == null)
                        return;

                    if (!TryParseRequest(header, out Uri target, out string forwardedHeader))
                    {
                        await SendStatus(clientStream, "400 Bad Request", cancellationToken);
                        return;
                    }

                    Socket server;
                    try
                    {
                        server = await Connect(target.IdnHost, target.Port, cancellationToken);
                    }
                    catch (SocketException ex)
                    {
                        _logger.Debug($"Browser proxy is unable to connect to {target.Host}:{target.Port}: {ex.Message}");
                        await SendStatus(clientStream, "502 Bad Gateway", cancellationToken);
                        return;
                    }

                    using (server)
                    {
                        using NetworkStream serverStream = new NetworkStream(server);

                        if (forwardedHeader == null)
                            await clientStream.WriteAsync(Encoding.Latin1.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), cancellationToken);
                        else
                            await serverStream.WriteAsync(Encoding.Latin1.GetBytes(forwardedHeader), cancellationToken);

                        if (remainder.Length > 0)
                            await serverStream.WriteAsync(remainder, cancellationToken);

                        await Relay(clientStream, client, serverStream, server, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                //Expected when either side drops the connection
                _logger.Trace($"Browser proxy connection closed: {ex.Message}");
            }
            catch (Exception ex)
            {
                _logger.Error($"Browser proxy error: {ex}");
            }
        }

        /// <summary>
        /// Read everything up to the end of the request header
        /// </summary>
        /// <returns>Header including the empty line (null if the connection was closed or the header is too big) and any data received after it</returns>
        private static async Task<(string, byte[])> ReadHeader(Stream stream, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[MaxHeaderSize];
            int length = 0;

            while (length < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
                if (read == 0)
                    return (null, null);

                length += read;

                int end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
                if (end >= 0)
                {
                    end += 4;
                    return (Encoding.Latin1.GetString(buffer, 0, end), buffer[end..length]);
                }
            }

            return (null, null);
        }

        /// <summary>
        /// Parse proxy request
        /// </summary>
        /// <param name="header">Request header</param>
        /// <param name="target">Server to connect to</param>
        /// <param name="forwardedHeader">Header which should be sent to the server, null if this is a request to create a tunnel (CONNECT)</param>
        /// <returns>False if request is not valid</returns>
        internal static bool TryParseRequest(string header, out Uri target, out string forwardedHeader)
        {
            target = null;
            forwardedHeader = null;

            string[] lines = header.Split("\r\n");
            string[] requestLine = lines[0].Split(' ');
            if (requestLine.Length != 3)
                return false;

            if (requestLine[0] == "CONNECT")
                return Uri.TryCreate($"http://{requestLine[1]}", UriKind.Absolute, out target);

            if (!Uri.TryCreate(requestLine[1], UriKind.Absolute, out target) || target.Scheme != Uri.UriSchemeHttp)
                return false;

            //Next request on this connection might be for a different server, so ask for the connection to be closed after the response
            IEnumerable<string> headers = lines.Skip(1)
                .Where(x => x.Length > 0 &&
                            !x.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) &&
                            !x.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
                .Append("Connection: close");

            forwardedHeader = $"{requestLine[0]} {target.PathAndQuery} {requestLine[2]}\r\n{string.Join("\r\n", headers)}\r\n\r\n";
            return true;
        }

        /// <summary>
        /// Connect to the server, IPv4 addresses are tried first
        /// </summary>
        private static async Task<Socket> Connect(string host, int port, CancellationToken cancellationToken)
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);

            SocketException lastException = new SocketException((int)SocketError.HostNotFound);
            foreach (IPAddress address in addresses.OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                Socket socket = null;
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ConnectTimeout);
                try
                {
                    //Do not use dual-stack sockets here, see NetworkHelper.PreferIPv4
                    socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
                    return socket;
                }
                catch (SocketException ex)
                {
                    socket?.Dispose();
                    lastException = ex;
                }
                catch (OperationCanceledException)
                {
                    socket?.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                    lastException = new SocketException((int)SocketError.TimedOut);
                }
            }

            throw lastException;
        }

        private static async Task Relay(Stream clientStream, Socket client, Stream serverStream, Socket server, CancellationToken cancellationToken)
        {
            Task upload = Copy(clientStream, serverStream, server, cancellationToken);
            Task download = Copy(serverStream, clientStream, client, cancellationToken);

            Task first = await Task.WhenAny(upload, download);
            if (!first.IsCompletedSuccessfully)
            {
                //One of the connections is broken, close both to stop the other copy operation
                client.Dispose();
                server.Dispose();
            }

            await Task.WhenAll(upload, download);
        }

        private static async Task Copy(Stream source, Stream destination, Socket destinationSocket, CancellationToken cancellationToken)
        {
            await source.CopyToAsync(destination, cancellationToken);
            destinationSocket.Shutdown(SocketShutdown.Send);
        }

        private static async Task SendStatus(Stream stream, string status, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(Encoding.Latin1.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cancellationToken);
        }

        public void Dispose()
        {
            _cancellationTokenSource.Cancel();
            _listener.Stop();
        }
    }
}
