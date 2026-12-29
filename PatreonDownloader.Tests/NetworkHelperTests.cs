using PatreonDownloader.Implementation.Helpers;
using Xunit;

namespace PatreonDownloader.Tests
{
    public class NetworkHelperTests
    {
        [Theory]
        [InlineData(true, null, true, true)]
        [InlineData(true, "", true, true)]
        [InlineData(true, null, false, false)]
        [InlineData(true, "0", true, false)]
        [InlineData(true, "1", true, false)]
        [InlineData(false, null, true, false)]
        public void ShouldDisableIPv6_ReturnsExpectedValue(bool isWindows, string userValue, bool hasIPv4Gateway, bool expected)
        {
            Assert.Equal(expected, NetworkHelper.ShouldDisableIPv6(isWindows, userValue, () => hasIPv4Gateway));
        }
    }
}
