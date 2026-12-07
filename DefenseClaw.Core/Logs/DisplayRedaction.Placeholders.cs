using System.Text;
using System.Text.RegularExpressions;

namespace DefenseClaw.Core.Logs;

public static partial class DisplayRedaction
{
    /// <summary>
    /// <see cref="Text"/> for audit detail shown in full: credentials masked, nothing cut (the limit is the text's own length), and the runtime's own
    /// <c>&lt;redacted len= sha=&gt;</c> placeholders kept as they are, so a reader can still see their length and digest. Each stretch between two
    /// placeholders is masked on its own, so a placeholder is never read as the value of the name before it. Text that stalls the placeholder scan is
    /// masked as a whole. Null and empty are empty.
    /// </summary>
    public static string KeepingPlaceholders(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        try
        {
            var shown = new StringBuilder(text.Length);
            var at = 0;
            foreach (Match match in RuntimePlaceholder().Matches(text))
            {
                shown.Append(Stretch(text[at..match.Index])).Append(match.Value);
                at = match.Index + match.Length;
            }

            return shown.Append(Stretch(text[at..])).ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            // Showing none of the placeholders is the safe answer when the scan stalls.
            return Stretch(text);
        }

        static string Stretch(string stretch) =>
            stretch.Length == 0 ? stretch : Text(stretch, Math.Max(stretch.Length, DefaultLimit));
    }

    [GeneratedRegex(@"<redacted(?: [^<>\s=]+=[^<>\s]*)*>", RegexOptions.CultureInvariant, 250)]
    private static partial Regex RuntimePlaceholder();
}
