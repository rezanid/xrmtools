namespace XrmTools.Runtime.Sql;

using System.Globalization;
using XrmTools.Environments;
using XrmTools.Runtime;
using XrmTools.Sql;

internal static class SqlDateFilters
{
    internal static bool IsComparison(string operation) => operation is "eq" or "ne" or "lt" or "le" or "gt" or "ge";

    internal static async Task<Dictionary<string, IReadOnlyDictionary<string, string?>>?> LoadBehaviorsAsync(
        SqlSelect query, Dictionary<string, ExplorerColumn>[] columns,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>> load, CancellationToken token)
    {
        Dictionary<string, Task<IReadOnlyDictionary<string, string?>>>? tables = null;
        foreach (var predicate in query.Predicates)
        {
            if (predicate.ColumnOperand is not null || !(predicate.IsHourRange || IsComparison(predicate.Operator))) continue;
            int source = query.SourceIndex(predicate.Column.Qualifier);
            var table = query.SourceAt(source).Table.Text;
            Add(table, columns[source], predicate);
        }
        for (int i = 0; i < query.Existences.Count; i++)
        {
            var exists = query.Existences[i];
            var table = exists.Source.Table.Text;
            foreach (var predicate in exists.Predicates)
                if (predicate.IsHourRange || IsComparison(predicate.Operator))
                    Add(table, columns[query.Joins.Length + 1 + i], predicate);
        }

        if (tables is null) return null;
        await Task.WhenAll(tables.Values);
        var results = new Dictionary<string, IReadOnlyDictionary<string, string?>>(tables.Count, StringComparer.Ordinal);
        foreach (var (table, result) in tables) results.Add(table, await result);
        return results;

        void Add(string table, Dictionary<string, ExplorerColumn> tableColumns, SqlPredicate predicate)
        {
            if (tables?.ContainsKey(table) == true) return;
            if (!tableColumns.TryGetValue(predicate.Column.Name.Text, out var column) ||
                column.ColumnType is not ("DateTime" or "DateTimeType")) return;
            (tables ??= new(StringComparer.Ordinal)).Add(table, load(table, token));
        }
    }

    internal static string? ExpectedFormat(string? behavior) => behavior switch
    {
        "UserLocal" => "an ISO 8601 timestamp with Z or an explicit offset",
        "DateOnly" => "a date in yyyy-MM-dd format",
        "TimeZoneIndependent" => "an ISO 8601 timestamp without an offset",
        _ => null
    };

    internal static string? Normalize(string value, string behavior)
    {
        var culture = CultureInfo.InvariantCulture;
        if (behavior == "UserLocal")
            return DataverseDateTime.TryOffsetTimestamp(value, out var instant)
                ? instant.UtcDateTime.ToString("O", culture) : null;

        if (behavior == "DateOnly")
            return DataverseDateTime.TryDate(value, out var date) ? date.ToString(DataverseDateTime.Date, culture) : null;

        return DataverseDateTime.TryTimestamp(value, out var dateTime) ? dateTime.ToString("O", culture) : null;
    }
}
