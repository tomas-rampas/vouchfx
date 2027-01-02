using System.Globalization;
using System.Text;

namespace Vouchfx.Engine.Abstractions;

/// <summary>
/// Makes text from a suite file safe to place inside one line of a message: a control character
/// in an authored name or value cannot break or reorder the line.
/// </summary>
/// <remarks>
/// Apply it to the authored part when the message is built. <see cref="DisplaySanitiser"/> cannot
/// replace it: that type works on a finished report text and keeps line feeds.
/// </remarks>
public static class AuthoredTextEscaper
{
    /// <summary>
    /// Shows each control, line-separator, paragraph-separator and format character as
    /// <c>\u</c> and four lowercase hexadecimal digits, one escape for each UTF-16 code unit.
    /// All other text is unchanged.
    /// </summary>
    /// <param name="text">The authored name or value.</param>
    /// <returns>The text with those characters escaped.</returns>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var escaped = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var length = char.IsSurrogatePair(text, index) ? 2 : 1;
            if (NeedsEscape(text, index))
            {
                foreach (var unit in text.AsSpan(index, length))
                    escaped.Append("\\u").Append(((int)unit).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                escaped.Append(text, index, length);
            }

            index += length - 1;
        }

        return escaped.ToString();
    }

    /// <summary>Classifies the whole code point at <paramref name="index"/>, not one half of a pair.</summary>
    private static bool NeedsEscape(string text, int index) =>
        char.IsControl(text, index)
        || CharUnicodeInfo.GetUnicodeCategory(text, index)
            is UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Format;
}
