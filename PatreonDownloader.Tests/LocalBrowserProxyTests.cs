using System;
using System.IO;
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

        private static int GetPort(TcpListener server) => ((IPEndPoint)server.LocalEndpoint).Port;

        [Fact]
        public async Task Connect_RelaysDataInBothDirections()
        {
            using LocalBrowserProxy proxy = new LocalBrowserProxy();
            TcpListener server = StartServer();
            try
            {
                using TcpClient client = await ConnectToProxy(proxy);
                //Data sent together with the request must not be lost
                await Send(client, $"CONNECT localhost:{GetPort(server)} HTTP/1.1\r\nHost: localhost\r\n\r\nping");

                using TcpClient connection = await server.AcceptTcpClientAsync().WaitAsync(Timeout);
                Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", await ReadHeader(client.GetStream()));

                client.Client.Shutdown(SocketShutdown.Send);
                Assert.Equal("ping", await ReadToEnd(connection.GetStream()));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task Connect_ServerResponds_ClientReceivesResponse()
        {
            using LocalBrowserProxy proxy = new LocalBrowserProxy();
            TcpListener server = StartServer();
            try
            {
                using TcpClient client = await ConnectToProxy(proxy);
                await Send(client, $"CONNECT 127.0.0.1:{GetPort(server)} HTTP/1.1\r\n\r\n");
                using (TcpClient connection = await server.AcceptTcpClientAsync().WaitAsync(Timeout))
                {
                    await ReadHeader(client.GetStream());
                    await Send(connection, "pong");
                }

                Assert.Equal("pong", await ReadToEnd(client.GetStream()));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task PlainHttp_ForwardsRequest()
        {
            using LocalBrowserProxy proxy = new LocalBrowserProxy();
            TcpListener server = StartServer();
            try
            {
                using TcpClient client = await ConnectToProxy(proxy);
                await Send(client, $"GET http://127.0.0.1:{GetPort(server)}/a?b=c HTTP/1.1\r\nHost: 127.0.0.1\r\nProxy-Connection: keep-alive\r\n\r\n");

                using (TcpClient connection = await server.AcceptTcpClientAsync().WaitAsync(Timeout))
                {
                    Assert.Equal("GET /a?b=c HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n", await ReadHeader(connection.GetStream()));
                    await Send(connection, "HTTP/1.1 204 No Content\r\n\r\n");
                }

                Assert.Equal("HTTP/1.1 204 No Content\r\n\r\n", await ReadToEnd(client.GetStream()));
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

            using LocalBrowserProxy proxy = new LocalBrowserProxy();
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
