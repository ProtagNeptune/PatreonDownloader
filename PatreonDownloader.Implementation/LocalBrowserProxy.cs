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
using PatreonDownloader.Implementation.Helpers;

namespace PatreonDownloader.Implementation
{
    /// <summary>
    /// Minimal HTTP proxy listening on the loopback interface. The built-in browser is pointed at it so that its web traffic
    /// is sent by this process. The browser and the downloader then use the same network route even if a VPN client
    /// applies its rules to each executable separately. Patreon may reject requests coming from a VPN address.
    /// Only this process and the processes started by it can use the proxy, and web servers on private addresses cannot be accessed through it.
    /// Windows only.
    /// </summary>
    public sealed class LocalBrowserProxy : IDisposable
    {
        internal const string ClientNotAllowedStatus = "403 Client Not Allowed";
        internal const string DestinationNotAllowedStatus = "403 Destination Not Allowed";

        private const int MaxHeaderSize = 64 * 1024;
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan HalfCloseTimeout = TimeSpan.FromSeconds(10);

        private readonly Logger _logger = LogManager.GetCurrentClassLogger();
        private readonly TcpListener _listener;
        private readonly Func<Socket, bool> _isAllowedClient;
        private readonly Func<IPAddress, int, bool> _isAllowedDestination;
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();

        /// <summary>
        /// Address of the proxy in the format accepted by the browser
        /// </summary>
        public string Address { get; }

        /// <summary>
        /// Start the proxy on a free port
        /// </summary>
        public LocalBrowserProxy() : this(WindowsProcessHelper.IsConnectedToOwnProcess, IsAllowedDestination)
        {
        }

        internal LocalBrowserProxy(Func<Socket, bool> isAllowedClient, Func<IPAddress, int, bool> isAllowedDestination)
        {
            _isAllowedClient = isAllowedClient;
            _isAllowedDestination = isAllowedDestination;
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

                    if (!_isAllowedClient(client))
                    {
                        _logger.Warn("Browser proxy has rejected a connection from another program");
                        await SendStatus(clientStream, ClientNotAllowedStatus, cancellationToken);
                        return;
                    }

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

                    if (server == null)
                    {
                        _logger.Debug($"Browser proxy has blocked the connection to {target.Host}:{target.Port}");
                        await SendStatus(clientStream, DestinationNotAllowedStatus, cancellationToken);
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

                        await Relay(clientStream, client, serverStream, server, forwardedHeader != null, cancellationToken);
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
        /// Read everything up to the end of the request or response header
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

            forwardedHeader = BuildHeader($"{requestLine[0]} {target.PathAndQuery} {requestLine[2]}", lines.Skip(1));
            return true;
        }

        /// <summary>
        /// Build request or response header which tells the receiver that the connection will not be reused
        /// </summary>
        private static string BuildHeader(string firstLine, IEnumerable<string> headers)
        {
            headers = headers
                .Where(x => x.Length > 0 &&
                            !x.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) &&
                            !x.StartsWith("Keep-Alive:", StringComparison.OrdinalIgnoreCase) &&
                            !x.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
                .Append("Connection: close");

            return $"{firstLine}\r\n{string.Join("\r\n", headers)}\r\n\r\n";
        }

        /// <summary>
        /// Only web server ports are allowed. This computer, private and link-local addresses are blocked.
        /// The address is checked after it was resolved, so web pages are not able to access them by using a custom domain name.
        /// 198.18.0.0/15 is not public but it is allowed on purpose, some VPN clients resolve all websites to it.
        /// </summary>
        internal static bool IsAllowedDestination(IPAddress address, int port)
        {
            if (port != 80 && port != 443)
                return false;

            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return false;

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                return !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6LinkLocal && !address.IsIPv6UniqueLocal && !address.IsIPv6SiteLocal;

            byte[] bytes = address.GetAddressBytes();
            return (bytes[0], bytes[1]) switch
            {
                (0 or 10, _) => false,
                (100, >= 64 and <= 127) => false,
                (169, 254) => false,
                (172, >= 16 and <= 31) => false,
                (192, 168) => false,
                _ => true
            };
        }

        /// <summary>
        /// Alternate between IPv6 and IPv4 addresses, starting with the first address provided by the system.
        /// The browser waits 30 seconds for a connection, so both have to be tried before that if one of them does not respond.
        /// </summary>
        internal static IEnumerable<IPAddress> AlternateAddressFamilies(IEnumerable<IPAddress> addresses)
        {
            return addresses
                .GroupBy(x => x.AddressFamily)
                .SelectMany(x => x.Select((address, index) => (address, index)))
                .OrderBy(x => x.index)
                .Select(x => x.address);
        }

        /// <summary>
        /// Connect to the server. Only IPv4 addresses are returned by the system if IPv6 is disabled, see NetworkHelper.PreferIPv4
        /// </summary>
        /// <returns>Connected socket or null if the destination is not allowed</returns>
        private async Task<Socket> Connect(string host, int port, CancellationToken cancellationToken)
        {
            IPAddress[] addresses = (await Dns.GetHostAddressesAsync(host, cancellationToken))
                .Where(x => _isAllowedDestination(x, port))
                .ToArray();
            if (addresses.Length == 0)
                return null;

            SocketException lastException = new SocketException((int)SocketError.HostNotFound);
            foreach (IPAddress address in AlternateAddressFamilies(addresses))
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

        private static async Task Relay(Stream clientStream, Socket client, Stream serverStream, Socket server, bool isPlainHttp, CancellationToken cancellationToken)
        {
            Task upload = Copy(clientStream, serverStream, server, cancellationToken);
            Task download = isPlainHttp
                ? CopyResponse(serverStream, clientStream, client, cancellationToken)
                : Copy(serverStream, clientStream, client, cancellationToken);

            Task both = Task.WhenAll(upload, download);

            Task first = await Task.WhenAny(upload, download);
            if (first.IsCompletedSuccessfully)
                await Task.WhenAny(both, Task.Delay(HalfCloseTimeout, cancellationToken));

            //Stops the other copy operation if it is still running
            client.Dispose();
            server.Dispose();

            await both;
        }

        private static async Task Copy(Stream source, Stream destination, Socket destinationSocket, CancellationToken cancellationToken)
        {
            await source.CopyToAsync(destination, cancellationToken);
            destinationSocket.Shutdown(SocketShutdown.Send);
        }

        /// <summary>
        /// Copy plain HTTP response and tell the browser not to send another request using this connection
        /// </summary>
        private static async Task CopyResponse(Stream source, Stream destination, Socket destinationSocket, CancellationToken cancellationToken)
        {
            (string header, byte[] remainder) = await ReadHeader(source, cancellationToken);
            if (header == null)
                throw new IOException("Server did not return a valid response");

            string[] lines = header.Split("\r\n");
            await destination.WriteAsync(Encoding.Latin1.GetBytes(BuildHeader(lines[0], lines.Skip(1))), cancellationToken);
            await destination.WriteAsync(remainder, cancellationToken);
            await Copy(source, destination, destinationSocket, cancellationToken);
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
