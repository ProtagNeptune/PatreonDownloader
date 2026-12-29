using PatreonDownloader.Implementation.Helpers;
using Xunit;

namespace PatreonDownloader.Tests
{
    public class NetworkHelperTests
    {
        [Theory]
        [InlineData(null, null, null, false)]
        [InlineData("NO_PROXY", null, null, false)]
        [InlineData("HTTP_PROXY", null, null, true)]
        [InlineData(null, "http://192.0.2.1/proxy.pac", null, true)]
        [InlineData(null, null, "socks=192.0.2.1:1080", true)]
        public void HasProxySettings_ReturnsExpectedValue(string variable, string configurationUrl, string proxy, bool expected)
        {
            Assert.Equal(expected, NetworkHelper.HasProxySettings(x => x == variable ? "192.0.2.1" : null, configurationUrl, proxy));
        }

        [Theory]
        [InlineData(true, null, true, true)]
        [InlineData(true, null, false, false)]
        [InlineData(true, "0", true, false)]
        [InlineData(false, null, true, false)]
        public void ShouldDisableIPv6_ReturnsExpectedValue(bool isWindows, string userValue, bool hasIPv4Connection, bool expected)
        {
            Assert.Equal(expected, NetworkHelper.ShouldDisableIPv6(isWindows, userValue, () => hasIPv4Connection));
        }

        [Theory]
        [InlineData(0x440, false)] //Internet over both
        [InlineData(0x040, false)] //Internet over IPv4
        [InlineData(0x420, true)] //Local network over IPv4, internet over IPv6
        [InlineData(0x000, false)] //Disconnected
        public void IsOnlyIPv6Online_ReturnsExpectedValue(int connectivity, bool expected)
        {
            Assert.Equal(expected, NetworkHelper.IsOnlyIPv6Online(connectivity));
        }
    }
}
