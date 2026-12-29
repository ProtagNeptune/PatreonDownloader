using System;
using System.Diagnostics;
using System.Threading.Tasks;
using PatreonDownloader.Implementation;
using PatreonDownloader.Implementation.Helpers;
using Xunit;

namespace PatreonDownloader.Tests
{
    public class WindowsProcessHelperTests
    {
        [Fact]
        public void IsOwnProcess_SystemProcess_ReturnsFalse()
        {
            Assert.False(WindowsProcessHelper.IsOwnProcess(4));
        }

        [Fact]
        public async Task Proxy_AcceptsConnectionFromIndirectChildProcess()
        {
            using LocalBrowserProxy proxy = new LocalBrowserProxy();
            //Same structure as the browser: connections are opened by a child process of the process started by us
            using Process process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c curl.exe -s -i -x {proxy.Address} http://localhost/")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            string output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));

            //Client is accepted, but the destination is not
            Assert.Contains(LocalBrowserProxy.DestinationNotAllowedStatus, output);
        }
    }
}
