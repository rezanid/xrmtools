#nullable enable
namespace XrmTools.DataverseExplorer.ViewModels;

using System;
using System.Globalization;
using System.Text.RegularExpressions;

internal static class ExplorerSearch
{
    private static readonly Regex UpdatedFilter = new(
        @"(?<!\S)updated:(?:""(?<duration>[0-9]+[hm])""|(?<duration>[0-9]+[hm]))(?!\S)\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static (string Text, TimeSpan? UpdatedWithin) Parse(string query)
    {
        TimeSpan? updatedWithin = null;
        var text = UpdatedFilter.Replace(query, match =>
        {
            var duration = match.Groups["duration"].Value;
            var ticksPerUnit = char.ToLowerInvariant(duration[duration.Length - 1]) == 'h'
                ? TimeSpan.TicksPerHour : TimeSpan.TicksPerMinute;
            var digits = duration.Substring(0, duration.Length - 1);
            var value = long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var units) &&
                units <= TimeSpan.MaxValue.Ticks / ticksPerUnit
                    ? TimeSpan.FromTicks(units * ticksPerUnit)
                    : TimeSpan.MaxValue;
            if (updatedWithin == null || value < updatedWithin) updatedWithin = value;
            return string.Empty;
        });
        return (text.Trim(), updatedWithin);
    }

    internal static DateTimeOffset? Cutoff(TimeSpan? updatedWithin)
    {
        if (updatedWithin is not { } duration) return null;
        var now = DateTimeOffset.UtcNow;
        return duration.Ticks >= now.Ticks ? DateTimeOffset.MinValue : now.Subtract(duration);
    }
}
