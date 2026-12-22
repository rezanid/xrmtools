namespace XrmTools.Runtime;

using System.Globalization;

internal static class DataverseDateTime
{
    internal const string Date = "yyyy-MM-dd";
    private const string Timestamp = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF";
    private static readonly string[] OffsetFormats =
        [Timestamp + "K", "yyyy-MM-dd'T'HH:mmK"];

    internal static string? BehaviorLabel(string? behavior) => behavior switch
    {
        "UserLocal" => "User Local",
        "DateOnly" => "Date Only",
        "TimeZoneIndependent" => "Time Zone Independent",
        _ => null
    };

    internal static bool TryDate(ReadOnlySpan<char> value, out DateOnly date) =>
        DateOnly.TryParseExact(value, Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    internal static bool TryTimestamp(ReadOnlySpan<char> value, out DateTime timestamp) =>
        DateTime.TryParseExact(value, Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp);

    internal static bool TryOffsetTimestamp(ReadOnlySpan<char> value, out DateTimeOffset instant)
    {
        // The general DateTimeOffset parser assumes the local machine's time zone when the suffix is omitted.
        if (!(value.EndsWith("Z", StringComparison.Ordinal) || value.Length >= 22 && value[^6] is '+' or '-'))
        {
            instant = default;
            return false;
        }
        return DateTimeOffset.TryParseExact(value, OffsetFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out instant);
    }

    internal static string? DateLiteralExample(string type) => type switch
    {
        "Edm.Date" => "2026-03-01",
        "Edm.DateTimeOffset" => "2026-03-01T00:00:00Z",
        _ => null
    };

    internal static bool MatchesEdmLiteral(ReadOnlySpan<char> value, string type) => type switch
    {
        "Edm.Date" => TryDate(value, out _),
        "Edm.DateTimeOffset" => TryOffsetTimestamp(value, out _),
        _ => true
    };

    internal static bool IsFetchXmlDate(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (TryDate(value, out _) || TryTimestamp(value, out _) || TryOffsetTimestamp(value, out _)) return true;
        // FetchXML also accepts dates in the user's format. Leave culture-specific spellings to Dataverse.
        return value.Length < 10 || value[4] != '-' || value[7] != '-'
            ? !value.IsEmpty && char.IsAsciiDigit(value[0]) && value.IndexOfAny('/', '-', '.') >= 0
            : DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _);
    }
}
