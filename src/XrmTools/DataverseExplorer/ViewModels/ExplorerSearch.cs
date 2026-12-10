#nullable enable
namespace XrmTools.DataverseExplorer.ViewModels;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

[Flags]
internal enum ExplorerSearchKind
{
    None = 0,
    Table = 1,
    Column = 2,
    Package = 4,
    Assembly = 8
}

internal static class ExplorerSearch
{
    private const string QualifierNames = "table|entity|column|field|pluginpackage|pluginassembly";
    private static readonly Regex NameFilter = new(
        @"(?<!\S)(?<kind>" + QualifierNames + @"):[^\S\r\n]*" +
        @"(?:""(?<name>[^""]+)""(?!\S)|(?<name>(?!(?:" + QualifierNames + @"|updated):)[^""\s].*?)(?=\s+(?:" +
        QualifierNames + @"|updated):|\s*\z))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UpdatedFilter = new(
        @"(?<!\S)updated:(?:""(?<duration>[0-9]+[hm])""|(?<duration>[0-9]+[hm]))(?!\S)\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static (string Text, TimeSpan? UpdatedWithin, Dictionary<ExplorerSearchKind, List<string>> Names) ParseBrowseQuery(string query)
    {
        var names = new Dictionary<ExplorerSearchKind, List<string>>();
        var remainder = NameFilter.Replace(query, match =>
        {
            var name = match.Groups["name"].Value.Trim();
            if (name.Length == 0) return match.Value;
            var kind = match.Groups["kind"].Value.ToLowerInvariant() switch
            {
                "table" or "entity" => ExplorerSearchKind.Table,
                "column" or "field" => ExplorerSearchKind.Column,
                "pluginpackage" => ExplorerSearchKind.Package,
                _ => ExplorerSearchKind.Assembly
            };
            if (!names.TryGetValue(kind, out var values)) names.Add(kind, values = []);
            values.Add(name);
            return string.Empty;
        });
        var (text, updatedWithin) = Parse(remainder);
        return (text, updatedWithin, names);
    }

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
