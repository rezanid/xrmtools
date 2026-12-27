namespace XrmTools.Runtime.Sql;

using System.Globalization;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;
using XrmTools.Runtime;
using XrmTools.Sql;

internal static class SqlDateFilters
{
    internal static bool IsComparison(string operation) => operation is "eq" or "ne" or "lt" or "le" or "gt" or "ge";

    internal static async Task<Dictionary<string, IReadOnlyDictionary<string, string?>>?> LoadBehaviorsAsync(
        SqlSelect query, Dictionary<string, DataverseColumnMetadata>[] columns,
        IDataverseMetadataSession metadata, CancellationToken token)
    {
        Dictionary<string, HashSet<string>>? tables = null;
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
        token.ThrowIfCancellationRequested();
        var names = tables.ToArray();
        var reads = new Task<IReadOnlyDictionary<string, string?>>[names.Length];
        for (int i = 0; i < names.Length; i++)
            reads[i] = metadata.GetDateTimeBehaviorsAsync(names[i].Key, names[i].Value);
        var values = await Task.WhenAll(reads);
        var results = new Dictionary<string, IReadOnlyDictionary<string, string?>>(names.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length; i++) results.Add(names[i].Key, values[i]);
        return results;

        void Add(string table, Dictionary<string, DataverseColumnMetadata> tableColumns, SqlPredicate predicate)
        {
            if (!tableColumns.TryGetValue(predicate.Column.Name.Text, out var column) ||
                column.ColumnType is not ("DateTime" or "DateTimeType")) return;
            if (column.LogicalName is not { } name) return;
            if (!(tables ??= new(StringComparer.OrdinalIgnoreCase)).TryGetValue(table, out var attributes))
                tables.Add(table, attributes = new(StringComparer.OrdinalIgnoreCase));
            attributes.Add(name);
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
