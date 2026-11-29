using System.Text;
using Newtonsoft.Json.Linq;

namespace PatreonDownloader.Implementation
{
    /// <summary>
    /// Helper used to convert Patreon post content (content_json_string, a TipTap/ProseMirror document) into HTML,
    /// so it can be scanned for external urls the same way as the former HTML "content" field
    /// </summary>
    public static class PatreonContentJsonHelper
    {
        /// <summary>
        /// Convert content_json_string into HTML.
        /// Only the parts needed for url extraction are kept: text, links (link marks and link nodes),
        /// call to action buttons and images.
        /// </summary>
        /// <param name="contentJson">Value of content_json_string</param>
        /// <returns>HTML string, empty string if there is no content</returns>
        /// <exception cref="Newtonsoft.Json.JsonReaderException">Content is not valid JSON</exception>
        public static string ToHtml(string contentJson)
        {
            if (string.IsNullOrWhiteSpace(contentJson))
                return string.Empty;

            JToken root = JToken.Parse(contentJson);
            StringBuilder html = new StringBuilder();
            ProcessNode(html, root);
            return html.ToString();
        }

        private static void ProcessNode(StringBuilder html, JToken token)
        {
            if (token is JArray array)
            {
                foreach (JToken child in array)
                    ProcessNode(html, child);
                return;
            }

            if (token is not JObject node)
                return;

            string type = (string)node["type"];
            JObject attrs = node["attrs"] as JObject;

            if (type == "text")
            {
                ProcessText(html, node);
                return;
            }

            if (type == "hardBreak")
            {
                html.Append("<br/>");
                return;
            }

            string tag = type switch
            {
                "paragraph" => "p",
                "heading" => "h3",
                "bulletList" => "ul",
                "orderedList" => "ol",
                "listItem" => "li",
                "blockquote" => "blockquote",
                _ => "div"
            };

            html.Append('<').Append(tag).Append('>');

            // Image nodes (attrs.src)
            string src = GetString(attrs, "src");
            if (!string.IsNullOrWhiteSpace(src))
                html.Append("<img src=\"").Append(EncodeAttribute(src)).Append("\"/>");

            // Link nodes (attrs.href) and call to action buttons (attrs.button_link)
            string href = GetString(attrs, "href") ?? GetString(attrs, "button_link");
            if (!string.IsNullOrWhiteSpace(href))
                html.Append("<a href=\"").Append(EncodeAttribute(href)).Append("\">");

            ProcessNode(html, node["content"]);

            if (!string.IsNullOrWhiteSpace(href))
                html.Append("</a>");

            html.Append("</").Append(tag).Append('>');
        }

        private static void ProcessText(StringBuilder html, JObject node)
        {
            string text = EncodeText((string)node["text"] ?? string.Empty);

            int openedLinks = 0;
            if (node["marks"] is JArray marks)
            {
                foreach (JToken mark in marks)
                {
                    if (mark is not JObject markObject || (string)markObject["type"] != "link")
                        continue;

                    string href = GetString(markObject["attrs"] as JObject, "href");
                    if (string.IsNullOrWhiteSpace(href))
                        continue;

                    html.Append("<a href=\"").Append(EncodeAttribute(href)).Append("\">");
                    openedLinks++;
                }
            }

            html.Append(text);

            for (int i = 0; i < openedLinks; i++)
                html.Append("</a>");
        }

        // Minimal escaping: the url extractors read attribute values as-is (only "&amp;" is turned back into "&"),
        // so full HTML encoding (e.g. of non-ASCII characters) would break urls
        private static string EncodeAttribute(string value)
        {
            return value
                .Replace("&", "&amp;")
                .Replace("\"", "%22")
                .Replace("<", "%3C")
                .Replace(">", "%3E");
        }

        private static string EncodeText(string value)
        {
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;");
        }

        private static string GetString(JObject attrs, string name)
        {
            if (attrs == null)
                return null;

            JToken value = attrs[name];
            return value != null && value.Type == JTokenType.String ? (string)value : null;
        }
    }
}
