namespace XrmTools.Cli.Sql;

using System.Globalization;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using XrmTools.Cli.FetchXml;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.Runtime.Sql;
using XrmTools.Runtime.Metadata;
using XrmTools.Sql;

internal sealed record SqlOutputColumn(string Name, string Type, Dictionary<string, string>? ChoiceLabels = null,
    string? SourceTable = null, string? SourceName = null);
internal sealed record SqlOperator(int Id, string Kind, string Location, int[] Inputs,
    string[]? Delegated = null, string? Entity = null, string? RequestId = null, SqlHavingPlan? Having = null);
internal sealed record SqlExplanation(int SchemaVersion, string Kind, int RootId, SqlOperator[] Operators,
    SqlOutputColumn[] Columns, string Environment, SqlWildcardExpansion? Wildcard = null, SqlWildcardExpansion[]? Wildcards = null,
    SqlWindow? Window = null, string[]? EffectiveOrder = null);
internal sealed record SqlPreparedQuery(SqlFetchXmlPlan Translation, string EntitySet, SqlOutputColumn[] Columns, string[] Delegated,
    SqlHavingPlan? Having = null, SqlWildcardExpansion? Wildcard = null, SqlWildcardExpansion[]? Wildcards = null,
    string[]? EffectiveOrder = null)
{
    private const string LookupLogicalNameSuffix = "@Microsoft.Dynamics.CRM.lookuplogicalname";

    internal SqlExplanation Explain(string environment)
    {
        var fetch = new SqlOperator(1, "FetchXmlQuery", "dataverse", [], Delegated, Translation.Table, "q1");
        return Having is null
            ? new(1, "planned", 2, [fetch, new(2, "Output", "client", [1])], Columns, environment, Wildcard, Wildcards,
                Translation.Window, EffectiveOrder)
            : new(1, "planned", 3, [fetch, new(2, "Having", "client", [1], Having: Having),
                new(3, "Output", "client", [2])], Columns, environment, Wildcard, Wildcards);
    }

    internal static Func<JArray, JArray> CreateProjection(string fetchXml, IReadOnlyList<SqlOutputColumn> columns)
    {
        var fields = columns.Select(column => new ResultField(column, column.Name)).ToArray();
        if (fetchXml.Contains("<link-entity", StringComparison.Ordinal))
        {
            var positions = new Dictionary<string, int>(fields.Length, StringComparer.Ordinal);
            for (int i = 0; i < fields.Length; i++) positions.Add(fields[i].Column.Name, i);
            foreach (var link in XElement.Parse(fetchXml).Descendants("link-entity"))
            {
                if ((string?)link.Attribute("alias") is not { } linkAlias) continue;
                foreach (var field in link.Elements("attribute"))
                {
                    if ((string?)field.Attribute("name") is not { } name) continue;
                    var alias = (string?)field.Attribute("alias");
                    if (positions.TryGetValue(alias ?? name, out int index))
                        fields[index] = new(fields[index].Column, alias, $"{linkAlias}_x002e_{name}", $"{linkAlias}.{name}");
                }
            }
        }

        return rows =>
        {
            var result = new JArray();
            foreach (JObject row in rows)
            {
                var projected = new JObject();
                foreach (var field in fields)
                {
                    string? valueKey = field.Alias;
                    var value = valueKey is not null ? row[valueKey] : null;
                    if (value is null && SqlQueryService.IsLookup(field.Column.Type) && field.Alias is { } lookupAlias)
                    {
                        valueKey = "_" + lookupAlias + "_value";
                        value = row[valueKey];
                    }
                    if (value is null && field.Encoded is { } encoded)
                    {
                        valueKey = encoded;
                        value = row[valueKey];
                        if (value is null)
                        {
                            valueKey = field.Qualified!;
                            value = row[valueKey];
                        }
                    }
                    if (SqlQueryService.IsLookup(field.Column.Type) && value is not null && value.Type != JTokenType.Null)
                    {
                        if (value is not JValue { Type: JTokenType.String, Value: string id } || !Guid.TryParse(id, out _))
                            throw new ConnectionException($"Dataverse returned an invalid lookup value for '{field.Column.Name}'.");
                        string? target = row[valueKey! + LookupLogicalNameSuffix] is JValue { Type: JTokenType.String, Value: string logicalName }
                            && !string.IsNullOrWhiteSpace(logicalName) ? logicalName : null;
                        var display = row[valueKey! + FetchXmlResultSet.FormattedValueSuffix] is JValue { Type: JTokenType.String, Value: string label }
                            && !string.IsNullOrWhiteSpace(label) ? label : id;
                        projected.Add(field.Column.Name, new JObject { ["id"] = id, ["logicalName"] = target });
                        projected.Add(field.Column.Name + FetchXmlResultSet.FormattedValueSuffix, display);
                    }
                    else if (field.Column.Type == "MultiSelectPicklist" && value is not null && value.Type != JTokenType.Null)
                    {
                        if (value is not JValue { Type: JTokenType.String, Value: string text })
                            throw new ConnectionException($"Dataverse returned an invalid multi-select Choice value for '{field.Column.Name}'.");
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            projected.Add(field.Column.Name, JValue.CreateNull());
                            continue;
                        }
                        var ids = new JArray();
                        var labels = new List<string>();
                        foreach (var part in text.Split(','))
                        {
                            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                                throw new ConnectionException($"Dataverse returned an invalid multi-select Choice value for '{field.Column.Name}'.");
                            ids.Add(id);
                            var key = id.ToString(CultureInfo.InvariantCulture);
                            labels.Add(field.Column.ChoiceLabels?.TryGetValue(key, out var label) == true ? label : key);
                        }
                        projected.Add(field.Column.Name, ids);
                        projected.Add(field.Column.Name + FetchXmlResultSet.FormattedValueSuffix, string.Join("; ", labels));
                    }
                    else projected.Add(field.Column.Name, value ?? JValue.CreateNull());
                }
                result.Add(projected);
            }
            return result;
        };
    }

    private readonly record struct ResultField(SqlOutputColumn Column, string? Alias, string? Encoded = null, string? Qualified = null);
}

internal static class SqlQueryService
{
    internal static SqlSelect ParseAndValidate(string source) => SqlPlanningService.ParseAndValidate(source);

    internal static async Task<SqlPreparedQuery> PrepareAsync(string source, SqlSelect query,
        Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata, CancellationToken token,
        IReadOnlyDictionary<string, string>? parameters = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        return await PrepareValidatedAsync(source, query, loadMetadata, token, parameters, loadDateBehaviors, loadStringLengths);
    }

    internal static async Task<SqlPreparedQuery> PrepareAsync(string source, SqlSelect query,
        IDataverseMetadataSession metadataSession, CancellationToken token,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        return await PrepareValidatedAsync(source, query, metadataSession, token, parameters);
    }

    internal static async Task<SqlPreparedQuery> PrepareValidatedAsync(string source, SqlSelect query,
        Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata, CancellationToken token,
        IReadOnlyDictionary<string, string>? parameters = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        var plan = await SqlPlanningService.PrepareAsync(source, query, loadMetadata, token, parameters, loadDateBehaviors, loadStringLengths);
        return ToPrepared(plan);
    }

    internal static async Task<SqlPreparedQuery> PrepareValidatedAsync(string source, SqlSelect query,
        IDataverseMetadataSession metadataSession, CancellationToken token,
        IReadOnlyDictionary<string, string>? parameters = null) =>
        ToPrepared(await SqlPlanningService.PrepareAsync(source, query, metadataSession, token, parameters));

    internal static Task<SqlCodeGenerationPlan> PrepareCodeAsync(string source, SqlSelect query,
        Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata, CancellationToken token,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        return PrepareCodeValidatedAsync(source, query, loadMetadata, token, loadDateBehaviors, loadStringLengths);
    }

    internal static Task<SqlCodeGenerationPlan> PrepareCodeAsync(string source, SqlSelect query,
        IDataverseMetadataSession metadataSession, CancellationToken token)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        return PrepareCodeValidatedAsync(source, query, metadataSession, token);
    }

    internal static Task<SqlCodeGenerationPlan> PrepareCodeValidatedAsync(string source, SqlSelect query,
        Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata, CancellationToken token,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null) =>
        SqlPlanningService.PrepareCodeAsync(source, query, loadMetadata, token, loadDateBehaviors, loadStringLengths);

    internal static Task<SqlCodeGenerationPlan> PrepareCodeValidatedAsync(string source, SqlSelect query,
        IDataverseMetadataSession metadataSession, CancellationToken token) =>
        SqlPlanningService.PrepareCodeAsync(source, query, metadataSession, token);

    internal static Task ValidateAsync(SqlSelect query, DataverseTableMetadata[] metadata,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors,
        CancellationToken token, Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        return SqlPlanningService.ValidateAsync(query, metadata, loadDateBehaviors, token, loadStringLengths);
    }

    internal static Task ValidateAsync(SqlSelect query, IDataverseMetadataSession metadataSession, CancellationToken token)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        return SqlPlanningService.ValidateAsync(query, metadataSession, token);
    }

    internal static Task ValidateAsync(SqlSelect query, Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata,
        CancellationToken token, Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        return ValidateValidatedAsync(query, loadMetadata, token, loadDateBehaviors, loadStringLengths);
    }

    internal static Task ValidateValidatedAsync(SqlSelect query, Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata,
        CancellationToken token, Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null) =>
        SqlPlanningService.ValidateAsync(query, loadMetadata, token, loadDateBehaviors, loadStringLengths);

    internal static Task ValidateValidatedAsync(SqlSelect query, IDataverseMetadataSession metadataSession, CancellationToken token) =>
        SqlPlanningService.ValidateAsync(query, metadataSession, token);

    internal static FetchXmlRun Start(SqlPreparedQuery prepared, BackendConnections connections, EnvironmentProfile profile) =>
        new FetchXmlQueryClient(connections, profile).CreateRun(prepared.Translation.FetchXml, prepared.EntitySet,
            SqlPreparedQuery.CreateProjection(prepared.Translation.FetchXml, prepared.Columns),
            having: prepared.Having, window: prepared.Translation.Window);

    internal static bool IsLookup(string type) => SqlPlanningService.IsLookup(type);

    internal static bool SupportsAggregateOperand(SqlAggregateKind aggregate, string type) =>
        SqlPlanningService.SupportsAggregateOperand(aggregate, type);

    internal static bool SupportsCurrentUserColumn(SqlCurrentUser predicate, string type) =>
        SqlPlanningService.SupportsCurrentUserColumn(predicate, type);

    internal static SqlPreparedQuery ToPrepared(SqlPlan plan) =>
        new(plan.Translation, plan.EntitySet,
            Array.ConvertAll(plan.Columns, column => new SqlOutputColumn(column.Name, column.Type,
                SourceTable: column.SourceTable, SourceName: column.SourceName)),
            plan.Delegated, plan.Having, plan.Wildcard, plan.Wildcards, plan.EffectiveOrder);
}
