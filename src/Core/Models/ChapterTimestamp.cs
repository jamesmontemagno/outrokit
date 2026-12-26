using System.Globalization;

namespace PodcastMetadataGenerator.Core.Models;

internal static class ChapterTimestamp
{
    public static string Format(long seconds) => seconds >= 3600
        ? FormattableString.Invariant($"{seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}")
        : FormattableString.Invariant($"{seconds / 60:D2}:{seconds % 60:D2}");

    public static bool TryParse(string timestamp, out long seconds)
    {
        seconds = 0;
        var parts = timestamp.Split(':');
        if (parts.Length is not (2 or 3) || parts[0].Length is < 1 or > 2 ||
            parts.Skip(1).Any(part => part.Length != 2) ||
            parts.Any(part => part.Any(c => !char.IsAsciiDigit(c))))
            return false;

        var minutes = int.Parse(parts[^2], CultureInfo.InvariantCulture);
        var remainder = int.Parse(parts[^1], CultureInfo.InvariantCulture);
        if (minutes >= 60 || remainder >= 60)
            return false;

        var hours = parts.Length == 3 ? int.Parse(parts[0], CultureInfo.InvariantCulture) : 0;
        seconds = hours * 3600L + minutes * 60 + remainder;
        return true;
    }
}
