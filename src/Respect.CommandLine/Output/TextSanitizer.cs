using System.Globalization;
using System.Text;

namespace Respect.CommandLine;

/// <summary>
/// Escapes characters that would let untrusted text drive a terminal or forge lines in it.
/// </summary>
/// <remarks>
/// Diagnostics and help echo declarations and command-line tokens back to a person. A raw ESC can
/// emit ANSI/OSC sequences, and a raw newline can forge the next line of an error or help page.
/// Escaping keeps the original text inspectable while making it inert on the terminal; JSON output
/// keeps the original value because JSON encoding already confines it to a string.
/// </remarks>
internal static class TextSanitizer
{
    internal static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var needsEscape = false;

        foreach (var character in text)
        {
            if (NeedsEscape(character))
            {
                needsEscape = true;
                break;
            }
        }

        if (!needsEscape)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);

        foreach (var character in text)
        {
            if (NeedsEscape(character))
            {
                builder.Append("\\u");
                builder.Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static bool NeedsEscape(char character)
        => char.IsControl(character) || character is '\u2028' or '\u2029';
}
