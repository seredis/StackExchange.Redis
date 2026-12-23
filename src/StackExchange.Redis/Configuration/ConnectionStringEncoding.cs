using System;
using System.Text;

namespace StackExchange.Redis.Configuration
{
    /// <summary>
    /// The <c>encode=%</c> convention for configuration strings (#680): every token after the directive is
    /// percent-encoded, as in a URI (RFC 3986), so that a value can contain a comma, a space at either end, a
    /// control character or a literal <c>%</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Strict, on purpose.</b> <c>+</c> is a literal plus (that it means a space is form encoding, not URI
    /// encoding, and passwords often contain one), and a malformed escape fails the parse rather than passing
    /// through, which is what <see cref="Uri.UnescapeDataString(string)"/> does: a mistyped password should be
    /// an error at the line that has it, not an authentication failure later.
    /// </para>
    /// <para>
    /// <b>Written only when needed, and minimally.</b> <see cref="ConfigurationOptions.ToString()"/> uses it only
    /// when some value could not otherwise round-trip, and then escapes only what has to be escaped, so the
    /// string stays readable and every string that works today is written exactly as before.
    /// </para>
    /// </remarks>
    internal static class ConnectionStringEncoding
    {
        internal const string Directive = "encode";
        internal const string Percent = "%";

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>Whether a value, written unencoded, would not read back as itself.</summary>
        /// <param name="value">The value.</param>
        /// <param name="isEndPoint">Whether it is written as a token of its own, where an <c>=</c> would make it a key.</param>
        internal static bool NeedsEncoding(string? value, bool isEndPoint = false)
        {
            if (string.IsNullOrEmpty(value)) return false;
            if (char.IsWhiteSpace(value![0]) || char.IsWhiteSpace(value[value.Length - 1])) return true; // trimmed away
            foreach (var c in value)
            {
                if (c is ',' or '%' || char.IsControl(c) || (isEndPoint && c == '=')) return true;
            }
            return false;
        }

        /// <summary>Escape what must be escaped, and nothing else.</summary>
        internal static string Encode(string value, bool isEndPoint = false)
        {
            if (string.IsNullOrEmpty(value)) return value;
            int first = 0, last = value.Length - 1;
            while (first <= last && char.IsWhiteSpace(value[first])) first++;
            while (last >= first && char.IsWhiteSpace(value[last])) last--;

            var sb = new StringBuilder(value.Length + 8);
            var utf8 = new byte[4];
            for (int i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (i < first || i > last || c is ',' or '%' || char.IsControl(c) || (isEndPoint && c == '='))
                {
                    if (char.IsSurrogate(c))
                    {
                        // never escaped by the rules above, but be exact if that changes
                        sb.Append(c);
                        continue;
                    }

                    var n = StrictUtf8.GetBytes(value, i, 1, utf8, 0);
                    for (int j = 0; j < n; j++)
                    {
                        sb.Append('%').Append(Hex[utf8[j] >> 4]).Append(Hex[utf8[j] & 0xF]);
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        private const string Hex = "0123456789ABCDEF";

        /// <summary>Decode an RFC 3986 percent-encoded token; throws on a malformed escape or invalid UTF-8.</summary>
        internal static string Decode(string token)
        {
            if (token.IndexOf('%') < 0) return token;

            var sb = new StringBuilder(token.Length);
            var bytes = new byte[token.Length / 3];
            int i = 0;
            while (i < token.Length)
            {
                if (token[i] != '%')
                {
                    sb.Append(token[i++]);
                    continue;
                }

                // a run of escapes is one byte sequence: a multi-byte character spans several
                int count = 0, start = i;
                while (i < token.Length && token[i] == '%')
                {
                    if (i + 2 >= token.Length || FromHex(token[i + 1]) is not { } hi || FromHex(token[i + 2]) is not { } lo)
                    {
                        throw new ArgumentException($"The configuration token '{token}' has an invalid escape at position {i}: an encoded value uses '%' followed by two hex digits, and a literal '%' is written '%25'.");
                    }

                    bytes[count++] = (byte)((hi << 4) | lo);
                    i += 3;
                }

                try
                {
                    sb.Append(StrictUtf8.GetString(bytes, 0, count));
                }
                catch (DecoderFallbackException)
                {
                    throw new ArgumentException($"The configuration token '{token}' has escapes at position {start} that are not valid UTF-8.");
                }
            }

            return sb.ToString();
        }

        private static int? FromHex(char c) => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => null,
        };
    }
}
