using System.Text.RegularExpressions;

namespace iucs.ace.application.Common
{
    /// <summary>
    /// Strips markup down to a readable plain-text line. Used both when a notification is
    /// first written (<see cref="Services.NotificationService"/>) and to backfill rows
    /// written before that stripping existed (<see cref="Services.NotificationService"/>
    /// callers predate it, so old <c>Notification.Body</c> values still hold raw HTML).
    /// </summary>
    public static class HtmlText
    {
        // The later entries of each are previous brands, still present in notifications stored before the rename.
        private static readonly string[] Headers = ["ACE Education (I)", "ACE Education", "The ACE Education"];
        private static readonly string[] Footers = ["ACE Education (I) · Read · Write · Speak", "ACE Education · Read · Write · Speak", "The ACE Education · Read · Write · Speak"];

        public static string PlainTextFromHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return html;
            }

            var text = Regex.Replace(html, "<[^>]+>", " ");
            text = System.Net.WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"\s+", " ").Trim();

            foreach (var header in Headers.Where(h => text.StartsWith(h, StringComparison.Ordinal)).Take(1))
            {
                text = text[header.Length..].TrimStart();
            }
            foreach (var footer in Footers.Where(f => text.EndsWith(f, StringComparison.Ordinal)).Take(1))
            {
                text = text[..^footer.Length].TrimEnd();
            }

            return text;
        }
    }
}
