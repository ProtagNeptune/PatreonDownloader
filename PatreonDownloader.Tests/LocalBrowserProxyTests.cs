using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using PatreonDownloader.Implementation;
using PatreonDownloader.Implementation.Models;
using UniversalDownloaderPlatform.Common.Interfaces.Models;
using UniversalDownloaderPlatform.PuppeteerEngine.Interfaces;
using Xunit;

namespace PatreonDownloader.Tests
{
    public class LocalBrowserProxyTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        private static async Task<TcpClient> ConnectToProxy(LocalBrowserProxy proxy)
        {
            TcpClient client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, new Uri(proxy.Address).Port).WaitAsync(Timeout);
            return client;
        }

        private static async Task Send(TcpClient client, string text)
        {
            await client.GetStream().WriteAsync(Encoding.Latin1.GetBytes(text)).AsTask().WaitAsync(Timeout);
        }

        private static async Task<string> ReadHeader(Stream stream)
        {
            StringBuilder header = new StringBuilder();
            byte[] buffer = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n") &&
                   await stream.ReadAsync(buffer).AsTask().WaitAsync(Timeout) > 0)
                header.Append((char)buffer[0]);
            return header.ToString();
        }

        private static async Task<string> ReadToEnd(Stream stream)
        {
            using StreamReader reader = new StreamReader(stream, Encoding.Latin1);
            return await reader.ReadToEndAsync().WaitAsync(Timeout);
        }

        private static TcpListener StartServer()
        {
            TcpListener server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            return server;
        }

        private static LocalBrowserProxy CreateUnrestrictedProxy() => new LocalBrowserProxy(_ => true, (_, _) => true);

        private static int GetPort(TcpListener server) => ((IPEndPoint)server.LocalEndpoint).Port;

        [Fact]
        public async Task Connect_RelaysDataInBothDirections()
        {
            using LocalBrowserProxy proxy = CreateUnrestrictedProxy();
            TcpListener server = StartServer();
            try
            {
                using TcpClient client = await ConnectToProxy(proxy);
                //Not available from TcpClient after the shutdown
                NetworkStream clientStream = client.GetStream();

                //Data sent together with the request must not be lost
                await Send(client, $"CONNECT localhost:{GetPort(server)} HTTP/1.1\r\nHost: localhost\r\n\r\nping");

                using (TcpClient connection = await server.AcceptTcpClientAsync().WaitAsync(Timeout))
                {
                    Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", await ReadHeader(clientStream));

                    //Response must be delivered even if the client has finished sending data
                    client.Client.Shutdown(SocketShutdown.Send);
                    using StreamReader reader = new StreamReader(connection.GetStream(), Encoding.Latin1, leaveOpen: true);
                    Assert.Equal("ping", await reader.ReadToEndAsync().WaitAsync(Timeout));
                    await Send(connection, "pong");
                }

                Assert.Equal("pong", await ReadToEnd(clientStream));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task PlainHttp_ForwardsRequest()
        {
            using LocalBrowserProxy proxy = CreateUnrestrictedProxy();
            TcpListener server = StartServer();
            try
            {
                using TcpClient client = await ConnectToProxy(proxy);
                await Send(client, $"POST http://127.0.0.1:{GetPort(server)}/a?b=c HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 4\r\nProxy-Connection: keep-alive\r\n\r\n");

                using (TcpClient connection = await server.AcceptTcpClientAsync().WaitAsync(Timeout))
                {
                    Assert.Equal("POST /a?b=c HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 4\r\nConnection: close\r\n\r\n", await ReadHeader(connection.GetStream()));

                    //Request body must be delivered before the server responds
                    await Send(client, "ping");
                    byte[] body = new byte[4];
                    await connection.GetStream().ReadExactlyAsync(body).AsTask().WaitAsync(Timeout);
                    Assert.Equal("ping", Encoding.Latin1.GetString(body));

                    await Send(connection, "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: keep-alive\r\n\r\npong");
                }

                Assert.Equal("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong", await ReadToEnd(client.GetStream()));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task ServerNotAvailable_ReturnsBadGateway()
        {
            TcpListener server = StartServer();
            int port = GetPort(server);
            server.Stop();

            using LocalBrowserProxy proxy = CreateUnrestrictedProxy();
            using TcpClient client = await ConnectToProxy(proxy);
            await Send(client, $"CONNECT 127.0.0.1:{port} HTTP/1.1\r\n\r\n");

            Assert.StartsWith("HTTP/1.1 502 ", await ReadToEnd(client.GetStream()));
        }

        [Theory]
        [InlineData("GET / HTTP/1.1\r\n\r\n")]
        [InlineData("GET ftp://example.com/ HTTP/1.1\r\n\r\n")]
        [InlineData("hello\r\n\r\n")]
        public async Task InvalidRequest_ReturnsBadRequest(string request)
        {
            using LocalBrowserProxy proxy = new LocalBrowserProxy();
            using TcpClient client = await ConnectToProxy(proxy);
            await Send(client, request);

            Assert.StartsWith("HTTP/1.1 400 ", await ReadToEnd(client.GetStream()));
        }

        [Fact]
        public async Task LocalDestination_ReturnsForbidden()
        {
            using LocalBrowserProxy proxy = new LocalBrowserProxy();
            using TcpClient client = await ConnectToProxy(proxy);
            await Send(client, "CONNECT localhost:443 HTTP/1.1\r\n\r\n");

            Assert.StartsWith($"HTTP/1.1 {LocalBrowserProxy.DestinationNotAllowedStatus}\r\n", await ReadToEnd(client.GetStream()));
        }

        [Fact]
        public async Task ClientNotAllowed_ReturnsForbidden()
        {
            using LocalBrowserProxy proxy = new LocalBrowserProxy(_ => false, (_, _) => true);
            using TcpClient client = await ConnectToProxy(proxy);
            await Send(client, "CONNECT localhost:443 HTTP/1.1\r\n\r\n");

            Assert.StartsWith($"HTTP/1.1 {LocalBrowserProxy.ClientNotAllowedStatus}\r\n", await ReadToEnd(client.GetStream()));
        }

        [Theory]
        [InlineData("104.16.24.14", 443, true)]
        [InlineData("104.16.24.14", 80, true)]
        [InlineData("2606:4700::6810:180e", 443, true)]
        [InlineData("104.16.24.14", 22, false)]
        [InlineData("127.0.0.1", 443, false)]
        [InlineData("0.0.0.0", 443, false)]
        [InlineData("10.0.0.1", 443, false)]
        [InlineData("100.64.0.1", 443, false)]
        [InlineData("169.254.1.1", 443, false)]
        [InlineData("172.31.0.1", 443, false)]
        [InlineData("172.32.0.1", 443, true)]
        [InlineData("192.168.1.1", 443, false)]
        [InlineData("::ffff:192.168.1.1", 443, false)]
        [InlineData("::1", 443, false)]
        [InlineData("fd00::1", 443, false)]
        [InlineData("fe80::1", 443, false)]
        public void IsAllowedDestination_ReturnsExpectedValue(string address, int port, bool expected)
        {
            Assert.Equal(expected, LocalBrowserProxy.IsAllowedDestination(IPAddress.Parse(address), port));
        }

        [Theory]
        [InlineData("192.0.2.1 192.0.2.2 2001:db8::1 2001:db8::2", "192.0.2.1 2001:db8::1 192.0.2.2 2001:db8::2")]
        [InlineData("2001:db8::1 2001:db8::2 192.0.2.1", "2001:db8::1 192.0.2.1 2001:db8::2")]
        [InlineData("192.0.2.1 192.0.2.2", "192.0.2.1 192.0.2.2")]
        public void AlternateAddressFamilies_ReturnsExpectedOrder(string addresses, string expected)
        {
            Assert.Equal(expected, string.Join(" ", LocalBrowserProxy.AlternateAddressFamilies(addresses.Split(' ').Select(x => IPAddress.Parse(x)))));
        }

        [Fact]
        public async Task Dispose_StopsListening()
        {
            LocalBrowserProxy proxy = new LocalBrowserProxy();
            proxy.Dispose();

            await Assert.ThrowsAnyAsync<SocketException>(() => ConnectToProxy(proxy));
        }

        [Fact]
        public void Settings_BrowserProxyIsOnlyUsedByBrowser()
        {
            PatreonDownloaderSettings settings = new PatreonDownloaderSettings { BrowserProxyServerAddress = "http://127.0.0.1:1" };

            Assert.Equal("http://127.0.0.1:1", ((IPuppeteerSettings)settings).ProxyServerAddress);
            Assert.Null(((IUniversalDownloaderPlatformSettings)settings).ProxyServerAddress);
        }

        [Fact]
        public void Settings_WithoutBrowserProxy_BrowserUsesUserProxy()
        {
            PatreonDownloaderSettings settings = new PatreonDownloaderSettings { ProxyServerAddress = "socks5://127.0.0.1:2" };

            Assert.Equal("socks5://127.0.0.1:2", ((IPuppeteerSettings)settings).ProxyServerAddress);
        }
    }
}
