using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json;
using PatreonDownloader.Engine;
using PatreonDownloader.Implementation;
using UniversalDownloaderPlatform.Common.Interfaces;
using UniversalDownloaderPlatform.Common.Interfaces.Models;
using Xunit;

namespace PatreonDownloader.Tests
{
    public class PatreonContentJsonHelperTests
    {
        // Same structure as the content_json_string returned by the Patreon API
        private const string ContentJson =
            "{\"type\":\"doc\",\"content\":[" +
                "{\"type\":\"paragraph\",\"content\":[" +
                    "{\"type\":\"text\",\"text\":\"Download: \"}," +
                    "{\"type\":\"text\",\"marks\":[{\"type\":\"link\",\"attrs\":{\"href\":\"https://www.dropbox.com/s/abc/file.zip?dl=0&foo=bar\",\"target\":\"_blank\"}},{\"type\":\"bold\"}],\"text\":\"my file\"}" +
                "]}," +
                "{\"type\":\"paragraph\",\"content\":[{\"type\":\"hardBreak\"}]}," +
                "{\"type\":\"image\",\"attrs\":{\"src\":\"https://c10.patreonusercontent.com/4/patreon-media/p/post/1/0123456789abcdef0123456789abcdef/eyJ3Ijo2MjB9/1.png?token-time=1\",\"media_id\":\"42\"}}," +
                "{\"type\":\"cta\",\"attrs\":{\"button_link\":\"https://example.com/download\",\"button_text\":\"Get it\"}}," +
                "{\"type\":\"bulletList\",\"content\":[{\"type\":\"listItem\",\"content\":[{\"type\":\"paragraph\",\"content\":[" +
                    "{\"type\":\"link\",\"attrs\":{\"href\":\"https://drive.google.com/file/d/xyz/view\"},\"content\":[{\"type\":\"text\",\"text\":\"drive\"}]}" +
                "]}]}]}," +
                "{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"Mega key outside the link: <secret> & more\"}]}," +
                "{\"type\":\"video\",\"attrs\":{\"fallback_strategy\":\"fallback\",\"media_id\":\"588447586\"}}" +
            "]}";

        [Fact]
        public void ToHtml_LinksImagesAndButtons_AreConvertedToHtmlTags()
        {
            string html = PatreonContentJsonHelper.ToHtml(ContentJson);

            Assert.Contains("<a href=\"https://www.dropbox.com/s/abc/file.zip?dl=0&amp;foo=bar\">my file</a>", html);
            Assert.Contains("<img src=\"https://c10.patreonusercontent.com/4/patreon-media/p/post/1/0123456789abcdef0123456789abcdef/eyJ3Ijo2MjB9/1.png?token-time=1\"/>", html);
            Assert.Contains("<a href=\"https://example.com/download\">", html);
            Assert.Contains("<a href=\"https://drive.google.com/file/d/xyz/view\">drive</a>", html);
        }

        [Fact]
        public void ToHtml_Text_IsKeptAndEscaped()
        {
            string html = PatreonContentJsonHelper.ToHtml(ContentJson);

            Assert.Contains("Download: ", html);
            Assert.Contains("Mega key outside the link: &lt;secret&gt; &amp; more", html);
        }

        [Fact]
        public void ToHtml_AttributeWithQuotesAndNonAsciiCharacters_IsNotHtmlEncoded()
        {
            string html = PatreonContentJsonHelper.ToHtml(
                "{\"type\":\"doc\",\"content\":[{\"type\":\"text\",\"text\":\"x\",\"marks\":[{\"type\":\"link\",\"attrs\":{\"href\":\"https://example.com/café/\\\"a\\\"<b>\"}}]}]}");

            Assert.Contains("<a href=\"https://example.com/café/%22a%22%3Cb%3E\">x</a>", html);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ToHtml_NoContent_ReturnsEmptyString(string contentJson)
        {
            Assert.Equal(string.Empty, PatreonContentJsonHelper.ToHtml(contentJson));
        }

        [Fact]
        public void ToHtml_InvalidJson_Throws()
        {
            Assert.ThrowsAny<JsonException>(() => PatreonContentJsonHelper.ToHtml("<p>not json</p>"));
        }

        [Fact]
        public async Task ToHtml_ResultParsedByDefaultPlugin_ReturnsAllUrls()
        {
            PatreonDefaultPlugin plugin = new PatreonDefaultPlugin(new DummyWebDownloader());

            List<string> urls = await plugin.ExtractSupportedUrls(PatreonContentJsonHelper.ToHtml(ContentJson));

            Assert.Equal(new[]
            {
                "https://c10.patreonusercontent.com/4/patreon-media/p/post/1/0123456789abcdef0123456789abcdef/eyJ3Ijo2MjB9/1.png?token-time=1",
                "https://www.dropbox.com/s/abc/file.zip?dl=0&foo=bar",
                "https://example.com/download",
                "https://drive.google.com/file/d/xyz/view"
            }, urls);
        }

        private class DummyWebDownloader : IWebDownloader
        {
            public Task BeforeStart(IUniversalDownloaderPlatformSettings settings) => Task.CompletedTask;
            public void UpdateCookies(CookieCollection cookieCollection) { }
            public Task DownloadFile(string url, string path, string refererUrl = null) => Task.CompletedTask;
            public Task<string> DownloadString(string url, string refererUrl = null) => Task.FromResult(string.Empty);
        }
    }
}
