using System.Text;
using System.Xml;

namespace Jellyfin.Plugin.JavaScriptInjector.Helpers
{
    /// <summary>
    /// Removes characters that cannot be persisted safely in XML configuration files.
    /// </summary>
    public static class XmlSanitizer
    {
        public static string Sanitize(string? input, string fallback = "")
        {
            if (string.IsNullOrEmpty(input))
            {
                return fallback;
            }

            StringBuilder? builder = null;

            for (var index = 0; index < input.Length; index++)
            {
                var current = input[index];

                // Characters outside the BMP (emoji, many CJK and symbol characters) are
                // stored as a high/low surrogate pair. XmlConvert.IsXmlChar rejects each
                // half on its own, so valid pairs are checked and kept as a unit; only
                // unpaired surrogates are dropped.
                var keepCount = 0;
                if (char.IsHighSurrogate(current)
                    && index + 1 < input.Length
                    && XmlConvert.IsXmlSurrogatePair(input[index + 1], current))
                {
                    keepCount = 2;
                }
                else if (XmlConvert.IsXmlChar(current))
                {
                    keepCount = 1;
                }

                if (keepCount > 0)
                {
                    builder?.Append(input, index, keepCount);
                    index += keepCount - 1;
                    continue;
                }

                // First invalid character: copy everything valid before it.
                builder ??= new StringBuilder(input.Length).Append(input, 0, index);
            }

            return builder?.ToString() ?? input;
        }
    }
}
