namespace XrmTools.Cli.Sql;

using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using XrmTools.Cli.FetchXml;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.Sql;

internal sealed record SqlOutputColumn(string Name, string Type);
internal sealed record SqlOperator(int Id, string Kind, string Location, int[] Inputs,
    string[]? Delegated = null, string? Entity = null, string? RequestId = null, SqlHavingPlan? Having = null);
internal sealed record SqlExplanation(int SchemaVersion, string Kind, int RootId, SqlOperator[] Operators,
    SqlOutputColumn[] Columns, string Environment);
internal sealed record SqlPreparedQuery(SqlFetchXmlPlan Translation, string EntitySet, SqlOutputColumn[] Columns, string[] Delegated,
    SqlHavingPlan? Having = null)
{
    internal SqlExplanation Explain(string environment)
    {
        var fetch = new SqlOperator(1, "FetchXmlQuery", "dataverse", [], Delegated, Translation.Table, "q1");
        return Having is null
            ? new(1, "planned", 2, [fetch, new(2, "Output", "client", [1])], Columns, environment)
            : new(1, "planned", 3, [fetch, new(2, "Having", "client", [1], Having: Having),
                new(3, "Output", "client", [2])], Columns, environment);
    }

    internal static Func<JArray, JArray> CreateProjection(string fetchXml, IReadOnlyList<string> columns)
    {
        var fields = columns.Select(name => new ResultField(name, name)).ToArray();
        if (fetchXml.Contains("<link-entity", StringComparison.Ordinal))
        {
            var positions = new Dictionary<string, int>(fields.Length, StringComparer.Ordinal);
            for (int i = 0; i < fields.Length; i++) positions.Add(fields[i].Name, i);
            foreach (var link in XElement.Parse(fetchXml).Descendants("link-entity"))
            {
                if ((string?)link.Attribute("alias") is not { } linkAlias) continue;
                foreach (var field in link.Elements("attribute"))
                {
                    if ((string?)field.Attribute("name") is not { } name) continue;
                    var alias = (string?)field.Attribute("alias");
                    if (positions.TryGetValue(alias ?? name, out int index))
                        fields[index] = new(fields[index].Name, alias, $"{linkAlias}_x002e_{name}", $"{linkAlias}.{name}");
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
                    var value = field.Alias is { } alias ? row[alias] : null;
                    if (value is null && field.Encoded is { } encoded)
                        value = row[encoded] ?? row[field.Qualified!];
                    projected.Add(field.Name, value ?? JValue.CreateNull());
                }
                result.Add(projected);
            }
            return result;
        };
    }

    private readonly record struct ResultField(string Name, string? Alias, string? Encoded = null, string? Qualified = null);
}

internal static class SqlQueryService
{
    internal static async Task<SqlPreparedQuery> PrepareAsync(string source, SqlSelect query,
        Func<string, CancellationToken, Task<ExplorerTableMetadata>> loadMetadata, CancellationToken token,
        IReadOnlyDictionary<string, string>? parameters = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        token.ThrowIfCancellationRequested();
        DataverseSqlCompiler.ValidateQualifiers(query);
        var values = CheckParameters(query, parameters);
        var metadata = await LoadMetadataAsync(query, loadMetadata, token);
        var (output, _, bound, having) = await BindColumnsAsync(query, metadata, values, loadDateBehaviors, loadStringLengths, token);
        query = bound;
        var (plannedQuery, root) = PlanRead(query, metadata);
        query = plannedQuery;
        var entitySet = root.EntitySetName;
        if (string.IsNullOrEmpty(entitySet) || !entitySet.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ConnectionException($"Dataverse returned no valid entity set for '{query.Table.Text}'.");
        var delegated = new List<string> { "project" };
        if (query.Joins.Length != 0) delegated.Add("join");
        if (query.IsAggregate) delegated.Add("aggregate");
        if (query.Distinct) delegated.Add("distinct");
        if (query.GroupBy is not null) delegated.Add("group");
        if (query.Predicates.Count != 0 || query.Existences.Count != 0) delegated.Add("filter");
        if (query.Sort.Count != 0) delegated.Add("order");
        if (query.Limit.HasValue) delegated.Add("top");
        return new(DataverseSqlCompiler.Emit(query, source.Length, root.PrimaryIdAttribute, aliasLinkedColumns: false),
            entitySet, output, [.. delegated], having);
    }

    private static (SqlSelect Query, ExplorerTableMetadata Root) PlanRead(
        SqlSelect query, ExplorerTableMetadata[] metadata)
    {
        return !query.Distinct && query.Joins.Length == 1 && ReverseJoinForPaging(query, metadata[0], metadata[1]) is { } reversed
            ? (PlanOrder(reversed, [metadata[1], metadata[0]]), metadata[1])
            : (PlanOrder(query, metadata), metadata[0]);
    }

    private static SqlSelect? ReverseJoinForPaging(SqlSelect query, ExplorerTableMetadata root, ExplorerTableMetadata linked)
    {
        var join = query.Joins[0];
        if (join.IsLeft || query.Limit.HasValue || query.Predicates.Any(predicate => predicate.ColumnOperand is not null) ||
            query.Sort.Any(order => !query.IsLinked(order.Column)) ||
            root.PrimaryIdAttribute != join.ParentColumn.Text ||
            !IsLogicalName(linked.PrimaryIdAttribute) || !IsLogicalName(linked.EntitySetName) ||
            query.Columns.Any(column => !query.IsLinked(column.Column) && column.OutputName.Text == linked.PrimaryIdAttribute))
            return null;

        if (!HasLookup(root, linked, join.Source.Table.Text, join.LinkedColumn.Text, query.Table.Text, join.ParentColumn.Text) ||
            HasLookup(root, linked, query.Table.Text, join.ParentColumn.Text, join.Source.Table.Text, join.LinkedColumn.Text))
            return null;

        // Keep the original table qualifiers so projections, typed predicates and explicit sort keys retain their meaning.
        return query with
        {
            Table = join.Source.Table,
            Alias = join.Source.Alias,
            Joins = [new(new(query.Table, query.Alias), join.LinkedColumn, join.ParentColumn, 0)]
        };
    }

    internal static async Task<SqlCodeGenerationPlan> PrepareCodeAsync(string source, SqlSelect query,
        Func<string, CancellationToken, Task<ExplorerTableMetadata>> loadMetadata, CancellationToken token,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        DataverseSqlCompiler.ValidateQualifiers(query);
        var metadata = await LoadMetadataAsync(query, loadMetadata, token);
        var (_, types, bound, having) = await BindColumnsAsync(query, metadata, null, loadDateBehaviors, loadStringLengths, token);
        query = bound;
        // Generated helpers expose SDK Entity instances whose logical name and attributes depend on the FetchXML root.
        query = PlanOrder(query, metadata);
        if (types is null) return new(DataverseSqlCompiler.Emit(query, source.Length, metadata[0].PrimaryIdAttribute), [], having);

        var occurrences = new Dictionary<string, (List<int> Conditions, List<SqlCodeListValue> ListValues)>(types.Count, StringComparer.OrdinalIgnoreCase);
        int conditionIndex = 0;
        if (query.Filter is { } filter) CollectParameters(filter, query.Predicates);
        if (query.Having is { } havingFilter)
            foreach (var operand in havingFilter.ParameterOperands()) occurrences.TryAdd(operand.Parameter!, ([], []));
        return new(DataverseSqlCompiler.Emit(query, source.Length, metadata[0].PrimaryIdAttribute, parameterPlaceholders: true),
            occurrences.Select(pair => new SqlCodeParameter(pair.Key, types[pair.Key], [.. pair.Value.Conditions],
                pair.Value.ListValues.Count == 0 ? null : [.. pair.Value.ListValues])).ToArray(), having);

        void CollectParameters(SqlFilterGroup group, IReadOnlyList<SqlPredicate> predicates)
        {
            // Match Emit's depth-first condition order, including conditions inside link-entity filters.
            foreach (var term in group.Terms)
            {
                if (term.Group is { } nested) CollectParameters(nested, predicates);
                else if (term.ExistsIndex is { } existsIndex)
                {
                    var exists = query.Existences[existsIndex];
                    if (exists.Filter is { } childFilter) CollectParameters(childFilter, exists.Predicates);
                }
                else CollectPredicate(predicates[term.PredicateIndex]);
            }
        }

        void CollectPredicate(SqlPredicate predicate)
        {
            for (int j = 0; j < predicate.OperandCount; j++)
            {
                if (predicate.GetOperand(j).Parameter is not { } name) continue;
                if (!occurrences.TryGetValue(name, out var positions)) occurrences.Add(name, positions = ([], []));
                if (predicate.List is null) positions.Conditions.Add(conditionIndex);
                else positions.ListValues.Add(new(conditionIndex, j));
            }
            conditionIndex++;
        }
    }

    internal static async Task ValidateAsync(SqlSelect query, ExplorerTableMetadata[] metadata,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors, CancellationToken token,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        await BindColumnsAsync(query, metadata, null, loadDateBehaviors, loadStringLengths, token);
        PlanRead(query, metadata);
    }

    private static SqlSelect PlanOrder(SqlSelect query, ExplorerTableMetadata[] metadata)
    {
        if (query.Distinct)
        {
            var distinctSort = new List<SqlSort>(query.Sort);
            foreach (var term in distinctSort)
                if (!query.Columns.Any(column => SameColumn(column.Column, term.Column)))
                    throw new DataverseSqlException("ORDER BY in a DISTINCT query must reference a SELECT column.", term.Column.Name.Offset);
            if (!query.Limit.HasValue)
                foreach (var projection in query.Columns)
                    if (!distinctSort.Any(term => SameColumn(projection.Column, term.Column)))
                        distinctSort.Add(new(projection.Column, false));
            return query with { Sort = distinctSort };

            bool SameColumn(SqlColumn left, SqlColumn right) =>
                query.SourceIndex(left.Qualifier) == query.SourceIndex(right.Qualifier) && left.Name.Text == right.Name.Text;
        }
        if (query.IsAggregate)
        {
            var aggregateOrder = new List<SqlSort>(query.Sort.Count + (query.GroupBy?.Count ?? 0));
            foreach (var term in query.Sort)
            {
                var name = term.Column.Name;
                var projection = term.Column.Qualifier is null
                    ? query.Columns.FirstOrDefault(column => column.OutputName.Text == name.Text) : default;
                if (projection.OutputName.Text is null)
                    projection = query.Columns.FirstOrDefault(column => column.Aggregate == SqlAggregateKind.None && column.Column.Name.Text == name.Text);
                if (projection.OutputName.Text is null)
                    throw new DataverseSqlException("ORDER BY in an aggregate query must refer to a SELECT alias or a grouped column.", name.Offset);
                aggregateOrder.Add(new(new(projection.OutputName, null), term.Descending));
            }
            foreach (var column in query.Columns)
                if (column.Aggregate == SqlAggregateKind.None && !aggregateOrder.Any(order => order.Column.Name.Text == column.OutputName.Text))
                    aggregateOrder.Add(new(new(column.OutputName, null), false));
            return query with { Sort = aggregateOrder };
        }
        if (query.Limit.HasValue || query.Joins.Length == 0) return query;
        var sort = new List<SqlSort>(query.Sort);
        AppendPrimaryKey(metadata[0], query.Alias ?? query.Table);
        for (int i = 0; i < query.Joins.Length; i++)
        {
            var join = query.Joins[i];
            var parent = query.SourceAt(join.ParentIndex);
            // A lookup from an existing row introduces no additional rows to distinguish.
            if (!HasLookup(metadata[join.ParentIndex], metadata[i + 1], parent.Table.Text, join.ParentColumn.Text,
                join.Source.Table.Text, join.LinkedColumn.Text))
                AppendPrimaryKey(metadata[i + 1], join.Source.Qualifier);
        }
        return query with { Sort = sort };

        void AppendPrimaryKey(ExplorerTableMetadata table, SqlName qualifier)
        {
            var id = table.PrimaryIdAttribute;
            if (!IsLogicalName(id))
                throw new DataverseSqlException("Paging a join requires primary key metadata for both tables.", qualifier.Offset);
            if (!sort.Any(order => order.Column.Qualifier?.Text == qualifier.Text && order.Column.Name.Text == id))
                sort.Add(new(new(new(id!, qualifier.Offset), qualifier), false));
        }
    }

    internal static async Task ValidateAsync(SqlSelect query, Func<string, CancellationToken, Task<ExplorerTableMetadata>> loadMetadata,
        CancellationToken token, Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        var metadata = await LoadMetadataAsync(query, loadMetadata, token);
        await ValidateAsync(query, metadata, loadDateBehaviors, token, loadStringLengths);
    }

    private static async Task<ExplorerTableMetadata[]> LoadMetadataAsync(SqlSelect query,
        Func<string, CancellationToken, Task<ExplorerTableMetadata>> loadMetadata, CancellationToken token)
    {
        var root = loadMetadata(query.Table.Text, token);
        var byTable = new Dictionary<string, Task<ExplorerTableMetadata>>(StringComparer.Ordinal) { [query.Table.Text] = root };
        var tasks = new Task<ExplorerTableMetadata>[query.Joins.Length + 1 + query.Existences.Count];
        tasks[0] = root;
        for (int i = 0; i < query.Joins.Length; i++)
        {
            var table = query.Joins[i].Source.Table.Text;
            if (!byTable.TryGetValue(table, out var load))
                byTable.Add(table, load = loadMetadata(table, token));
            tasks[i + 1] = load;
        }
        for (int i = 0; i < query.Existences.Count; i++)
        {
            var table = query.Existences[i].Source.Table.Text;
            if (!byTable.TryGetValue(table, out var load))
                byTable.Add(table, load = loadMetadata(table, token));
            tasks[query.Joins.Length + 1 + i] = load;
        }
        return await Task.WhenAll(tasks);
    }

    private static Dictionary<string, string>? CheckParameters(SqlSelect query, IReadOnlyDictionary<string, string>? supplied)
    {
        Dictionary<string, string>? values = null;
        if (supplied is { Count: > 0 })
        {
            values = new(supplied.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in supplied)
            {
                if (!values.TryAdd(name, value))
                    throw new ConnectionConfigurationException($"SQL parameter @{name} was supplied more than once.");
                if (!query.ParameterOperands().Any(operand => string.Equals(operand.Parameter, name, StringComparison.OrdinalIgnoreCase)))
                    throw new ConnectionConfigurationException($"SQL parameter @{name} is not referenced by the query.");
            }
        }
        foreach (var operand in query.ParameterOperands())
        {
            var parameter = operand.Parameter!;
            if (values is null || !values.TryGetValue(parameter, out var value) || value is null)
                throw new DataverseSqlException($"Supply a value for SQL parameter @{parameter}.", operand.Offset);
            try { XmlConvert.VerifyXmlChars(value); }
            catch (XmlException)
            {
                throw new DataverseSqlException($"SQL parameter @{parameter} contains a character FetchXML cannot represent.", operand.Offset);
            }
        }
        return values;
    }

    private static async ValueTask<(SqlOutputColumn[] Columns, Dictionary<string, string>? Parameters, SqlSelect Bound,
        SqlHavingPlan? Having)> BindColumnsAsync(
        SqlSelect query, ExplorerTableMetadata[] metadata,
        IReadOnlyDictionary<string, string>? values,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths, CancellationToken token)
    {
        var columns = Array.ConvertAll(metadata, IndexColumns);
        var dates = loadDateBehaviors is null ? null : await SqlDateFilters.LoadBehaviorsAsync(query, columns, loadDateBehaviors, token);
        token.ThrowIfCancellationRequested();
        var aggregate = query.IsAggregate;
        if (query.Distinct && aggregate)
            throw new DataverseSqlException("SELECT DISTINCT does not support GROUP BY or aggregate projections.", query.Table.Offset);
        if (aggregate && (query.Joins.Length != 0 || query.Limit.HasValue))
            throw new DataverseSqlException("Aggregate queries currently support one table and no TOP.", query.Table.Offset);
        if (aggregate && query.Existences.Count != 0)
            throw new DataverseSqlException("EXISTS predicates currently support nonaggregate queries.", query.Existences[0].Source.Table.Offset);
        for (int i = 0; i < query.Joins.Length; i++)
        {
            var join = query.Joins[i];
            var parent = query.SourceAt(join.ParentIndex);
            var left = metadata[join.ParentIndex];
            var right = metadata[i + 1];
            var linkedTable = join.Source.Table.Text;
            bool verified = HasLookup(left, right, parent.Table.Text, join.ParentColumn.Text, linkedTable, join.LinkedColumn.Text)
                || HasLookup(left, right, linkedTable, join.LinkedColumn.Text, parent.Table.Text, join.ParentColumn.Text);
            if (!verified)
                throw new DataverseSqlException("JOIN ON must match a Dataverse lookup relationship between the two tables.", join.LinkedColumn.Offset);
        }
        for (int i = 0; i < query.Existences.Count; i++)
        {
            var exists = query.Existences[i];
            var inner = metadata[query.Joins.Length + 1 + i];
            if (!HasLookup(inner, metadata[0], exists.Source.Table.Text, exists.InnerLookup.Name.Text,
                query.Table.Text, exists.OuterKey.Name.Text))
                throw new DataverseSqlException("EXISTS correlation must match a direct Dataverse lookup from the inner table to the outer FROM table.",
                    exists.InnerLookup.Name.Offset);
        }
        if (query.Joins.Length != 0 && query.Columns.All(column => query.IsLinked(column.Column)))
            throw new DataverseSqlException("SELECT must include at least one column from the FROM table when using JOIN.", query.Columns[0].Column.Name.Offset);

        var output = new SqlOutputColumn[query.Columns.Count];
        var projected = new HashSet<string>(StringComparer.Ordinal);
        var lengthsByTable = new Dictionary<string, IReadOnlyDictionary<string, int?>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < output.Length; i++)
        {
            var projection = query.Columns[i];
            var name = projection.OutputName;
            if (!projected.Add(name.Text))
                throw new DataverseSqlException($"Column '{name.Text}' appears more than once in SELECT. Use distinct AS aliases.", name.Offset);
            if (projection.Aggregate == SqlAggregateKind.CountRows)
            {
                if (!IsLogicalName(metadata[0].PrimaryIdAttribute))
                    throw new DataverseSqlException("COUNT(*) requires Dataverse primary key metadata.", projection.Column.Name.Offset);
                output[i] = new(name.Text, "Integer");
                continue;
            }
            var column = FindColumn(projection.Column);
            var type = GetType(column);
            if (query.Distinct && type == "Memo")
                throw new DataverseSqlException("SELECT DISTINCT does not support Memo columns.", projection.Column.Name.Offset);
            if (query.Distinct && type == "String")
            {
                string table = query.SourceAt(query.SourceIndex(projection.Column.Qualifier)).Table.Text;
                if (!lengthsByTable.TryGetValue(table, out var lengths))
                {
                    if (loadStringLengths is null)
                        throw new DataverseSqlException($"String length metadata is unavailable for '{projection.Column.Name.Text}'.", projection.Column.Name.Offset);
                    lengthsByTable.Add(table, lengths = await loadStringLengths(table, token));
                }
                if (!lengths.TryGetValue(projection.Column.Name.Text, out var length) || length is null or <= 0)
                    throw new DataverseSqlException($"String length metadata is unavailable for '{projection.Column.Name.Text}'.", projection.Column.Name.Offset);
                if (length > 2000)
                    throw new DataverseSqlException($"SELECT DISTINCT cannot safely return '{projection.Column.Name.Text}' because its maximum length exceeds 2000 characters.", projection.Column.Name.Offset);
            }
            if (projection.Aggregate is SqlAggregateKind.CountColumn or SqlAggregateKind.CountDistinct)
            {
                output[i] = new(name.Text, "Integer");
                continue;
            }
            if (projection.Aggregate != SqlAggregateKind.None)
            {
                var extrema = projection.Aggregate is SqlAggregateKind.Min or SqlAggregateKind.Max;
                if (!SupportsAggregateOperand(projection.Aggregate, type))
                {
                    var operandTypes = extrema ? "a numeric or date and time column" : "a numeric column";
                    throw new DataverseSqlException($"{projection.Aggregate.ToString().ToUpperInvariant()} requires {operandTypes}. '{column.LogicalName}' is {type}.",
                        projection.Column.Name.Offset);
                }
                output[i] = new(name.Text, type);
                continue;
            }
            if (!CanReturn(type))
                throw new DataverseSqlException($"Projection of {column.ColumnType} columns is not supported.", name.Offset);
            if (aggregate && (query.GroupBy is null || !query.GroupBy.Any(group => group.Name.Text == projection.Column.Name.Text)))
                throw new DataverseSqlException($"Add '{projection.Column.Name.Text}' to GROUP BY or use an aggregate function.", projection.Column.Name.Offset);
            if (aggregate && type is "Memo" or "DateTime")
                throw new DataverseSqlException($"Grouping by {column.ColumnType} columns is not supported.", projection.Column.Name.Offset);
            output[i] = new(name.Text, type);
        }
        if (query.GroupBy is { } groupBy)
            foreach (var group in groupBy)
                if (!query.Columns.Any(column => column.Aggregate == SqlAggregateKind.None && column.Column.Name.Text == group.Name.Text))
                    throw new DataverseSqlException("Include every GROUP BY column in SELECT.", group.Name.Offset);

        Dictionary<string, string>? parameterTypes = null;
        var boundQuery = query;
        SqlPredicate[]? bound = null;
        for (int i = 0; i < query.Predicates.Count; i++)
        {
            var predicate = query.Predicates[i];
            var type = GetType(FindColumn(predicate.Column));
            if (predicate.ColumnOperand is { } other)
            {
                var leftSource = query.SourceIndex(predicate.Column.Qualifier);
                var rightSource = ResolveRightColumn(other);
                if (rightSource != leftSource)
                    throw new DataverseSqlException("Column-to-column comparisons across table scopes are not supported; both columns must belong to the same table.",
                        other.Name.Offset);
                if (leftSource != 0)
                    throw new DataverseSqlException("Column-to-column comparisons are currently supported only for the FROM table.",
                        other.Name.Offset);
                var rightType = GetType(columns[rightSource][other.Name.Text]);
                if (type != rightType)
                    throw new DataverseSqlException(
                        $"Column-to-column comparisons require matching column types. '{predicate.Column.Name.Text}' is {type}, but '{other.Name.Text}' is {rightType}.",
                        other.Name.Offset);
                if (type == "Memo" || !CanReturn(type))
                    throw new DataverseSqlException($"Column-to-column comparisons are not supported for {type} columns.", other.Name.Offset);
            }
            bound = BindPredicate(predicate, i, type, query.SourceAt(query.SourceIndex(predicate.Column.Qualifier)).Table.Text, bound);
        }
        SqlExists[]? boundExistences = null;
        for (int i = 0; i < query.Existences.Count; i++)
        {
            var exists = query.Existences[i];
            var innerMetadataIndex = query.Joins.Length + 1 + i;
            var innerColumns = columns[innerMetadataIndex];
            SqlPredicate[]? innerBound = null;
            for (int j = 0; j < exists.Predicates.Count; j++)
            {
                var predicate = exists.Predicates[j];
                if (!innerColumns.TryGetValue(predicate.Column.Name.Text, out var column))
                    throw new DataverseSqlException($"Unknown column '{predicate.Column.Name.Text}' on '{exists.Source.Table.Text}'.",
                        predicate.Column.Name.Offset);
                innerBound = BindPredicate(predicate, j, GetType(column), exists.Source.Table.Text, innerBound, exists.Predicates);
            }
            if (innerBound is not null)
            {
                boundExistences ??= query.Existences.ToArray();
                boundExistences[i] = exists with { Predicates = innerBound };
            }
        }
        if (bound is not null) boundQuery = boundQuery with { Predicates = bound };
        if (boundExistences is not null) boundQuery = boundQuery with { Exists = boundExistences };

        SqlPredicate[]? BindPredicate(SqlPredicate predicate, int index, string type, string table,
            SqlPredicate[]? target, IReadOnlyList<SqlPredicate>? source = null)
        {
            if (predicate.RelativeDate != SqlRelativeDate.None && type != "DateTime")
                throw new DataverseSqlException($"Relative-date predicates require a DateTime column. '{predicate.Column.Name.Text}' is {type}.",
                    predicate.Column.Name.Offset);
            if (!CanReturn(type))
                throw new DataverseSqlException($"Filtering on {type} columns is not supported.", predicate.Column.Name.Offset);
            SqlOperand[]? boundList = null;
            for (int j = 0; j < predicate.OperandCount; j++)
            {
                var operand = predicate.GetOperand(j);
                var resolved = BindOperand(predicate, operand,
                    predicate.RelativeDate is SqlRelativeDate.LastXDays or SqlRelativeDate.NextXDays ? "BigInt" : type, table);
                if (resolved == operand) continue;
                target ??= (source ?? query.Predicates).ToArray();
                if (predicate.List is null) target[index] = predicate with { Operand = resolved };
                else
                {
                    boundList ??= (SqlOperand[])predicate.List.Clone();
                    boundList[j] = resolved;
                }
            }
            if (boundList is not null) target![index] = predicate with { List = boundList };
            return target;
        }

        foreach (var sort in aggregate ? Array.Empty<SqlSort>() : query.Sort)
        {
            var type = GetType(FindColumn(sort.Column));
            if (!CanReturn(type) || type == "Memo")
                throw new DataverseSqlException($"Ordering by {type} columns is not supported.", sort.Column.Name.Offset);
        }

        var having = query.Having is { } filter ? BindHaving(filter) : null;
        return (output, parameterTypes, boundQuery, having);

        SqlHavingPlan BindHaving(SqlHaving condition)
        {
            if (condition.Terms is { } terms)
                return new(null, condition.Operator, null, Terms: Array.ConvertAll(terms, BindHaving));
            string alias = condition.Alias.Text;
            if (condition.Operator is "null" or "not-null") return new(alias, condition.Operator, null);
            string type = output.First(column => column.Name == alias).Type;
            if (!IsNumeric(type))
                throw new DataverseSqlException($"HAVING comparisons require a numeric aggregate. '{alias}' is {type}.", condition.Alias.Offset);

            var operand = condition.Operand;
            if (operand.Parameter is not null)
                operand = BindOperand(new(new(condition.Alias, null), condition.Operator), operand, type, query.Table.Text);
            if (operand.Parameter is { } parameter) return new(alias, condition.Operator, null, parameter, FloatingPoint: type == "Double");
            if (!decimal.TryParse(operand.Text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value))
                throw new DataverseSqlException("HAVING requires a numeric value within the supported decimal range.", operand.Offset);
            return new(alias, condition.Operator, value, FloatingPoint: type == "Double");
        }

        SqlOperand BindOperand(SqlPredicate predicate, SqlOperand operand, string type, string table)
        {
            if (predicate.IsRangeBound && !IsNumeric(type) && type is not ("Picklist" or "State" or "Status" or "DateTime"))
                throw new DataverseSqlException($"BETWEEN requires a numeric or date and time column. '{predicate.Column.Name.Text}' is {type}.", predicate.Column.Name.Offset);
            if (predicate.Operator is "like" or "not-like" && type is not ("String" or "Memo"))
                throw new DataverseSqlException($"LIKE requires a text column. '{predicate.Column.Name.Text}' is {type}.", predicate.Column.Name.Offset);
            var value = operand.Text;
            var isString = operand.IsString;
            var scalarEquality = predicate.Operator is "eq" or "ne";
            var equality = scalarEquality || predicate.Operator is "in" or "not-in";
            string? dateBehavior = null;
            string? dateFormat = null;
            if (type == "DateTime" && SqlDateFilters.IsComparison(predicate.Operator))
            {
                if (dates?.TryGetValue(table, out var behaviors) == true)
                    behaviors.TryGetValue(predicate.Column.Name.Text, out dateBehavior);
                dateFormat = SqlDateFilters.ExpectedFormat(dateBehavior);
                if (dateFormat is null)
                    throw new DataverseSqlException($"Date and time behavior is unavailable for '{predicate.Column.Name.Text}'.", predicate.Column.Name.Offset);
            }
            if (operand.Parameter is { } parameter)
            {
                if (type == "DateTime" && dateBehavior is null || type == "Boolean" && !scalarEquality || type == "Uniqueidentifier" && !equality)
                    throw new DataverseSqlException($"The comparison is not supported for {type} column '{predicate.Column.Name.Text}'.", operand.Offset);
                var parameterType = dateBehavior ?? (type switch { "Memo" => "String", "Picklist" or "State" or "Status" => "Integer", _ => type });
                parameterTypes ??= new(StringComparer.OrdinalIgnoreCase);
                if (!parameterTypes.TryAdd(parameter, parameterType) && parameterTypes[parameter] != parameterType)
                    throw new DataverseSqlException($"SQL parameter @{parameter} is used with incompatible column types.", operand.Offset);
                if (values is null) return operand;
                value = values[parameter];
                isString = type is "String" or "Memo" or "Uniqueidentifier" or "DateTime";
                if (type == "Boolean" && bool.TryParse(value, out var boolean))
                    value = boolean ? "1" : "0";
            }
            if (dateBehavior is not null)
            {
                if (isString && SqlDateFilters.Normalize(value!, dateBehavior) is { } normalized)
                    return new(normalized, true, operand.Offset);
                var target = operand.Parameter is { } dateParameter ? $"@{dateParameter}" : $"'{predicate.Column.Name.Text}'";
                throw new DataverseSqlException($"Use {dateFormat} for {target}.", operand.Offset);
            }
            if (predicate.RelativeDate is SqlRelativeDate.LastXDays or SqlRelativeDate.NextXDays)
            {
                if (isString || !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                    throw new DataverseSqlException("The day count must be a signed 64-bit integer.", operand.Offset);
                return new(value, false, operand.Offset);
            }
            var valid = type switch
            {
                "String" or "Memo" => isString,
                "Uniqueidentifier" => isString && equality && Guid.TryParse(value, out _),
                "Integer" or "Picklist" or "State" or "Status" => !isString &&
                    int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
                "BigInt" => !isString &&
                    long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
                "Decimal" or "Money" or "Double" => !isString &&
                    decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _),
                "Boolean" => !isString && scalarEquality && value is "0" or "1",
                "DateTime" => false,
                _ => false
            };
            if (!valid)
                throw new DataverseSqlException(operand.Parameter is { } name
                    ? $"Supply a valid {type} value for SQL parameter @{name}."
                    : $"The comparison is not supported for {type} column '{predicate.Column.Name.Text}'.", operand.Offset);
            return new(value, isString, operand.Offset);
        }

        ExplorerColumn FindColumn(SqlColumn name)
        {
            int source = query.SourceIndex(name.Qualifier);
            if (columns[source].TryGetValue(name.Name.Text, out var column)) return column;
            var table = query.SourceAt(source).Table.Text;
            throw new DataverseSqlException($"Unknown column '{name.Name.Text}' on '{table}'.", name.Name.Offset);
        }

        int ResolveRightColumn(SqlColumn name)
        {
            if (name.Qualifier is { } qualifier)
            {
                var source = query.SourceIndex(qualifier);
                if (!columns[source].ContainsKey(name.Name.Text))
                    throw new DataverseSqlException($"Unknown right-hand column '{name.Name.Text}' on '{query.SourceAt(source).Table.Text}'.",
                        name.Name.Offset);
                return source;
            }
            var matches = Enumerable.Range(0, query.Joins.Length + 1)
                .Where(index => columns[index].ContainsKey(name.Name.Text)).ToArray();
            if (matches.Length > 1)
                throw new DataverseSqlException($"Ambiguous right-hand column '{name.Name.Text}'. Qualify it with the table alias.",
                    name.Name.Offset);
            if (matches.Length == 0)
                throw new DataverseSqlException($"Unknown right-hand column '{name.Name.Text}'.", name.Name.Offset);
            return matches[0];
        }
    }

    private static Dictionary<string, ExplorerColumn> IndexColumns(ExplorerTableMetadata metadata)
    {
        var columns = new Dictionary<string, ExplorerColumn>(metadata.Columns.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var column in metadata.Columns)
            if (column.LogicalName is { } name && column.AttributeOf is null)
                columns.TryAdd(name, column);
        return columns;
    }

    private static bool HasLookup(ExplorerTableMetadata root, ExplorerTableMetadata linked,
        string referencingEntity, string referencingColumn, string referencedEntity, string referencedColumn)
    {
        return root.Relations.Any(Matches) || linked.Relations.Any(Matches);

        bool Matches(ExplorerRelation relation) => relation.Kind != ExplorerRelationKind.ManyToMany &&
            relation.ReferencingEntity == referencingEntity && relation.ReferencingAttribute == referencingColumn &&
            relation.ReferencedEntity == referencedEntity && relation.ReferencedAttribute == referencedColumn;
    }

    internal static FetchXmlRun Start(SqlPreparedQuery prepared, BackendConnections connections, EnvironmentProfile profile) =>
        new FetchXmlQueryClient(connections, profile).CreateRun(prepared.Translation.FetchXml, prepared.EntitySet,
            SqlPreparedQuery.CreateProjection(prepared.Translation.FetchXml, prepared.Columns.Select(column => column.Name).ToArray()),
            having: prepared.Having);

    private static string GetType(ExplorerColumn column) => column.ColumnType.EndsWith("Type", StringComparison.Ordinal)
        ? column.ColumnType[..^4] : column.ColumnType;

    private static bool CanReturn(string type) => type is "String" or "Memo" or "Uniqueidentifier" or "Integer" or "BigInt" or
        "Picklist" or "State" or "Status" or "Decimal" or "Money" or "Double" or "Boolean" or "DateTime";

    private static bool IsNumeric(string type) => type is "Integer" or "BigInt" or "Decimal" or "Money" or "Double";

    internal static bool SupportsAggregateOperand(SqlAggregateKind aggregate, string type) =>
        aggregate is SqlAggregateKind.None or SqlAggregateKind.CountColumn or SqlAggregateKind.CountDistinct || IsNumeric(type) ||
        aggregate is SqlAggregateKind.Min or SqlAggregateKind.Max && type == "DateTime";

    private static bool IsLogicalName(string? name) => !string.IsNullOrEmpty(name) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
