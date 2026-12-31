namespace XrmTools.Runtime.Sql;

using System.Globalization;
using System.Xml;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;
using XrmTools.Sql;

internal sealed record SqlWildcardExclusion(string Column, string Reason);
internal sealed record SqlWildcardExpansion(string[] Selected, SqlWildcardExclusion[] Excluded, string? Source = null);
internal sealed record SqlPlanColumn(string Name, string Type, string? SourceTable = null, string? SourceName = null);
internal sealed record SqlPlan(SqlFetchXmlPlan Translation, string EntitySet, SqlPlanColumn[] Columns, string[] Delegated,
    SqlHavingPlan? Having = null, SqlWildcardExpansion? Wildcard = null, SqlWildcardExpansion[]? Wildcards = null,
    string[]? EffectiveOrder = null);

internal static class SqlPlanningService
{
    internal static SqlSelect ParseAndValidate(string source)
    {
        var query = DataverseSqlCompiler.Parse(source);
        DataverseSqlCompiler.ValidateQualifiers(query);
        return query;
    }

    internal static async Task<SqlPlan> PrepareAsync(string source, SqlSelect query,
        Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata, CancellationToken token,
        IReadOnlyDictionary<string, string>? parameters = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
        => await PrepareAsync(source, query,
            new DelegateMetadataSession(loadMetadata, loadDateBehaviors, loadStringLengths, token), token, parameters);

    internal static Task<SqlPlan> PrepareAsync(string source, SqlSelect query,
        IDataverseMetadataSession metadataSession, CancellationToken token,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        token.ThrowIfCancellationRequested();
        return PrepareWithCheckedParametersAsync(source, query, metadataSession, token, CheckParameters(query, parameters));
    }

    internal static async Task<SqlPlan> PrepareWithCheckedParametersAsync(string source, SqlSelect query,
        IDataverseMetadataSession metadataSession, CancellationToken token, IReadOnlyDictionary<string, string>? values)
    {
        token.ThrowIfCancellationRequested();
        var metadata = await LoadMetadataAsync(query, metadataSession);
        query = ExpandWildcards(query, metadata, out var wildcards);
        var (output, _, bound, having) = await BindColumnsAsync(query, metadata, values, metadataSession, token);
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
            entitySet, output, [.. delegated], having,
            query.Joins.Length == 0 ? wildcards?.FirstOrDefault() : null,
            query.Joins.Length != 0 ? wildcards : null,
            query.Window is null ? null : query.Sort.Select(term =>
                term.Column.Name.Text + (term.Descending ? " DESC" : " ASC")).ToArray());
    }

    private static (SqlSelect Query, DataverseTableMetadata Root) PlanRead(
        SqlSelect query, DataverseTableMetadata[] metadata)
    {
        return !query.Distinct && query.Joins.Length == 1 && ReverseJoinForPaging(query, metadata[0], metadata[1]) is { } reversed
            ? (PlanOrder(reversed, [metadata[1], metadata[0]]), metadata[1])
            : (PlanOrder(query, metadata), metadata[0]);
    }

    private static SqlSelect? ReverseJoinForPaging(SqlSelect query, DataverseTableMetadata root, DataverseTableMetadata linked)
    {
        var join = query.Joins[0];
        if (join.IsLeft || query.Limit.HasValue || query.Predicates.Any(predicate => predicate.ColumnOperand is not null || predicate.IsHierarchy) ||
            query.Sort.Any(order => !query.IsLinked(order.Column)) ||
            !string.Equals(root.PrimaryIdAttribute, join.ParentColumn.Text, StringComparison.OrdinalIgnoreCase) ||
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
        Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata, CancellationToken token,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
        => await PrepareCodeAsync(source, query,
            new DelegateMetadataSession(loadMetadata, loadDateBehaviors, loadStringLengths, token), token);

    internal static async Task<SqlCodeGenerationPlan> PrepareCodeAsync(string source, SqlSelect query,
        IDataverseMetadataSession metadataSession, CancellationToken token)
    {
        var metadata = await LoadMetadataAsync(query, metadataSession);
        query = ExpandWildcards(query, metadata, out _);
        var (_, types, bound, having) = await BindColumnsAsync(query, metadata, null, metadataSession, token);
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

    internal static async Task ValidateAsync(SqlSelect query, DataverseTableMetadata[] metadata,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors, CancellationToken token,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
        => await ValidateAsync(query, new DelegateMetadataSession(CreatePreloadedLoader(query, metadata),
            loadDateBehaviors, loadStringLengths, token), token);

    internal static async Task ValidateAsync(SqlSelect query, IDataverseMetadataSession metadataSession, CancellationToken token)
    {
        var metadata = await LoadMetadataAsync(query, metadataSession);
        query = ExpandWildcards(query, metadata, out _);
        var (_, _, bound, _) = await BindColumnsAsync(query, metadata, null, metadataSession, token);
        PlanRead(bound, metadata);
    }

    private static SqlSelect ExpandWildcards(SqlSelect query, DataverseTableMetadata[] metadata, out SqlWildcardExpansion[]? expansions)
    {
        expansions = null;
        if (!query.Columns.Any(column => column.IsWildcard)) return query;
        var expansionsBySource = new Dictionary<int, SqlWildcardExpansion>();
        var projections = new List<SqlProjection>();
        foreach (var projection in query.Columns)
        {
            if (!projection.IsWildcard)
            {
                projections.Add(projection);
                continue;
            }
            int index = query.Joins.Length == 0 ? 0 : query.SourceIndex(projection.Column.Qualifier);
            var source = query.SourceAt(index);
            if (!expansionsBySource.TryGetValue(index, out var expansion))
                expansionsBySource.Add(index, expansion = ExpandWildcardSource(metadata[index], source,
                    projection.Column.Name.Offset, query.Joins.Length != 0));
            foreach (var name in expansion.Selected)
            {
                var column = new SqlColumn(new(name, projection.Column.Name.Offset), source.Alias);
                if (query.Joins.Length != 0)
                    column = column with { Qualifier = source.Qualifier };
                SqlName? alias = query.Joins.Length == 0 ? null : new($"{source.Qualifier.Text}.{name}", projection.Column.Name.Offset);
                projections.Add(new(column, alias, IsWildcardExpansion: true));
            }
        }
        expansions = expansionsBySource.Values.ToArray();
        return query with { Columns = projections };
    }

    private static SqlWildcardExpansion ExpandWildcardSource(DataverseTableMetadata table, SqlSource source, int offset, bool joined)
    {
        if (table.Columns.Length == 0)
            throw new DataverseSqlException($"Wildcard expansion requires column metadata for '{source.Table.Text}'.", offset);
        var selected = new List<string>();
        var excluded = new List<SqlWildcardExclusion>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns.OrderBy(column => column.LogicalName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(column => column.LogicalName, StringComparer.Ordinal))
        {
            var name = column.LogicalName;
            string? reason = !IsLogicalName(name) || !(char.IsAsciiLetter(name![0]) || name[0] == '_') ? "invalid or missing logical name" :
                column.IsValidForRead != true ? column.IsValidForRead == false ? "not readable" : "readability unavailable" :
                column.AttributeOf is not null ? "derived attribute" :
                !CanReturn(GetType(column)) && !IsLookup(GetType(column)) && GetType(column) != "MultiSelectPicklist"
                    ? $"unsupported type {column.ColumnType}" : null;
            if (reason is not null)
            {
                excluded.Add(new(name ?? "(missing logical name)", reason));
                continue;
            }
            if (!names.Add(name!))
                throw new DataverseSqlException($"Dataverse returned duplicate column metadata for '{name}'.", offset);
            selected.Add(name!);
        }
        if (selected.Count == 0)
            throw new DataverseSqlException($"Wildcard expansion found no supported readable columns for '{source.Table.Text}'.", offset);
        return new(selected.ToArray(), excluded.ToArray(), joined ? source.Qualifier.Text : null);
    }

    private static SqlSelect PlanOrder(SqlSelect query, DataverseTableMetadata[] metadata)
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
                    ? query.Columns.FirstOrDefault(column => string.Equals(column.OutputName.Text, name.Text, StringComparison.OrdinalIgnoreCase)) : default;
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
        if (query.Window is not null)
        {
            var id = metadata[0].PrimaryIdAttribute;
            if (!IsLogicalName(id))
                throw new DataverseSqlException("OFFSET/FETCH requires primary key metadata for stable ordering.", query.Table.Offset);
            if (query.Sort.Any(term => string.Equals(term.Column.Name.Text, id, StringComparison.OrdinalIgnoreCase) &&
                query.SourceIndex(term.Column.Qualifier) == 0))
                return query;
            return query with { Sort = [.. query.Sort, new(new(new(id!, query.Table.Offset), query.Alias ?? query.Table), false)] };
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

        void AppendPrimaryKey(DataverseTableMetadata table, SqlName qualifier)
        {
            var id = table.PrimaryIdAttribute;
            if (!IsLogicalName(id))
                throw new DataverseSqlException("Paging a join requires primary key metadata for both tables.", qualifier.Offset);
            if (!sort.Any(order => string.Equals(order.Column.Qualifier?.Text, qualifier.Text, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(order.Column.Name.Text, id, StringComparison.OrdinalIgnoreCase)))
                sort.Add(new(new(new(id!, qualifier.Offset), qualifier), false));
        }
    }

    internal static Task ValidateAsync(SqlSelect query, Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata,
        CancellationToken token, Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        var session = new DelegateMetadataSession(loadMetadata, loadDateBehaviors, loadStringLengths, token);
        return ValidateAsync(query, session, token);
    }

    private static async Task<DataverseTableMetadata[]> LoadMetadataAsync(SqlSelect query, IDataverseMetadataSession metadataSession)
    {
        var tasks = new Task<DataverseTableMetadata>[query.Joins.Length + 1 + query.Existences.Count];
        var requirements = BuildMetadataRequirements(query);
        for (int i = 0; i < tasks.Length; i++)
        {
            string table = i < query.Joins.Length + 1
                ? query.SourceAt(i).Table.Text
                : query.Existences[i - query.Joins.Length - 1].Source.Table.Text;
            var required = requirements[table];
            var read = required.Read;
            if (read is null)
            {
                var projection = DataverseTableProjection.SelectedColumns(
                    required.AllAttributes ? null : required.AttributeNames, required.IncludeRelationships);
                required.Read = read = metadataSession.GetTableAsync(table, projection);
            }
            tasks[i] = read;
        }
        return await Task.WhenAll(tasks);
    }

    private static Dictionary<string, MetadataRequirement> BuildMetadataRequirements(SqlSelect query)
    {
        var requirements = new Dictionary<string, MetadataRequirement>(StringComparer.OrdinalIgnoreCase);
        var relationships = query.Joins.Length != 0 || query.Existences.Count != 0;
        _ = Get(query.Table.Text);
        for (int i = 0; i < query.Joins.Length; i++) _ = Get(query.Joins[i].Source.Table.Text);
        for (int i = 0; i < query.Existences.Count; i++) _ = Get(query.Existences[i].Source.Table.Text);

        foreach (var projection in query.Columns)
        {
            if (projection.Aggregate == SqlAggregateKind.CountRows) continue;
            int source = query.Joins.Length == 0 ? 0 : query.SourceIndex(projection.Column.Qualifier);
            if (projection.IsWildcard) Get(query.SourceAt(source).Table.Text).AllAttributes = true;
            else Get(query.SourceAt(source).Table.Text).AttributeNames.Add(projection.Column.Name.Text);
        }
        foreach (var predicate in query.Predicates)
        {
            AddColumn(predicate.Column);
            if (predicate.ColumnOperand is { } operand) AddColumn(operand);
        }
        foreach (var sort in query.Sort) AddColumn(sort.Column);
        if (query.GroupBy is { } groupBy)
            foreach (var group in groupBy) Get(query.Table.Text).AttributeNames.Add(group.Name.Text);
        for (int i = 0; i < query.Joins.Length; i++)
        {
            var join = query.Joins[i];
            Get(query.SourceAt(join.ParentIndex).Table.Text).AttributeNames.Add(join.ParentColumn.Text);
            Get(join.Source.Table.Text).AttributeNames.Add(join.LinkedColumn.Text);
        }
        for (int i = 0; i < query.Existences.Count; i++)
        {
            var exists = query.Existences[i];
            Get(query.Table.Text).AttributeNames.Add(exists.OuterKey.Name.Text);
            var inner = Get(exists.Source.Table.Text);
            inner.AttributeNames.Add(exists.InnerLookup.Name.Text);
            foreach (var predicate in exists.Predicates)
            {
                inner.AttributeNames.Add(predicate.Column.Name.Text);
                if (predicate.ColumnOperand is { } operand) inner.AttributeNames.Add(operand.Name.Text);
            }
        }
        foreach (var requirement in requirements.Values) requirement.IncludeRelationships = relationships;
        return requirements;

        MetadataRequirement Get(string table)
        {
            if (!requirements.TryGetValue(table, out var requirement))
                requirements.Add(table, requirement = new());
            return requirement;
        }

        void AddColumn(SqlColumn column)
        {
            int source = query.SourceIndex(column.Qualifier);
            Get(query.SourceAt(source).Table.Text).AttributeNames.Add(column.Name.Text);
        }
    }

    private static Func<string, CancellationToken, Task<DataverseTableMetadata>> CreatePreloadedLoader(
        SqlSelect query, DataverseTableMetadata[] metadata)
    {
        var tables = new Dictionary<string, DataverseTableMetadata>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < query.Joins.Length + 1; i++)
            tables.TryAdd(query.SourceAt(i).Table.Text, metadata[i]);
        for (int i = 0; i < query.Existences.Count; i++)
            tables.TryAdd(query.Existences[i].Source.Table.Text, metadata[query.Joins.Length + 1 + i]);
        return (table, _) => Task.FromResult(tables.TryGetValue(table, out var value)
            ? value
            : throw new ConnectionConfigurationException($"Metadata for table '{table}' was not provided."));
    }

    private sealed class MetadataRequirement
    {
        public List<string> AttributeNames { get; } = [];
        public bool AllAttributes { get; set; }
        public bool IncludeRelationships { get; set; }
        public Task<DataverseTableMetadata>? Read { get; set; }
    }

    internal static Dictionary<string, string>? CheckParameters(SqlSelect query, IReadOnlyDictionary<string, string>? supplied)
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

    private static async ValueTask<(SqlPlanColumn[] Columns, Dictionary<string, string>? Parameters, SqlSelect Bound,
        SqlHavingPlan? Having)> BindColumnsAsync(
        SqlSelect query, DataverseTableMetadata[] metadata,
        IReadOnlyDictionary<string, string>? values,
        IDataverseMetadataSession metadataSession, CancellationToken token)
    {
        var columns = Array.ConvertAll(metadata, IndexColumns);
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
        if (query.Joins.Length != 0 && query.Columns.All(column => query.IsLinked(column.Column)) &&
            !query.Columns.Any(column => column.IsWildcardExpansion))
            throw new DataverseSqlException("SELECT must include at least one column from the FROM table when using JOIN.", query.Columns[0].Column.Name.Offset);

        var output = new SqlPlanColumn[query.Columns.Count];
        SqlProjection[]? boundColumns = null;
        var projected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            if (column.LogicalName is { } logicalName && logicalName != projection.Column.Name.Text)
            {
                boundColumns ??= query.Columns.ToArray();
                boundColumns[i] = projection with
                {
                    Column = projection.Column with { Name = projection.Column.Name with { Text = logicalName } },
                    Alias = projection.Alias ?? projection.OutputName
                };
            }
            var type = GetType(column);
            if (IsLookup(type) && (query.Distinct || aggregate || projection.Aggregate != SqlAggregateKind.None))
                throw new DataverseSqlException("Lookup, Customer, and Owner columns cannot be used with DISTINCT, GROUP BY, or aggregate arguments.",
                    projection.Column.Name.Offset);
            if (type == "MultiSelectPicklist" && (query.Distinct || aggregate || projection.Aggregate != SqlAggregateKind.None))
                throw new DataverseSqlException("Multi-select Choice columns cannot be used with DISTINCT, GROUP BY, or aggregate arguments.",
                    projection.Column.Name.Offset);
            if (query.Distinct && type == "Memo")
                throw new DataverseSqlException("SELECT DISTINCT does not support Memo columns.", projection.Column.Name.Offset);
            if (query.Distinct && type == "String")
            {
                string table = query.SourceAt(query.SourceIndex(projection.Column.Qualifier)).Table.Text;
                if (!lengthsByTable.TryGetValue(table, out var lengths))
                {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int j = 0; j < query.Columns.Count; j++)
                    {
                        var candidate = query.Columns[j];
                        if (candidate.Aggregate == SqlAggregateKind.CountRows || candidate.IsWildcard) continue;
                        int candidateSource = query.SourceIndex(candidate.Column.Qualifier);
                        if (!StringComparer.OrdinalIgnoreCase.Equals(
                            query.SourceAt(candidateSource).Table.Text, table)) continue;
                        if (columns[candidateSource].TryGetValue(candidate.Column.Name.Text, out var candidateColumn) &&
                            GetType(candidateColumn) == "String")
                            names.Add(candidateColumn.LogicalName ?? candidate.Column.Name.Text);
                    }
                    lengthsByTable.Add(table, lengths = await metadataSession.GetStringMaxLengthsAsync(table, names));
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
            if (type != "MultiSelectPicklist" && !IsLookup(type) && !CanReturn(type))
                throw new DataverseSqlException($"Projection of {column.ColumnType} columns is not supported.", name.Offset);
            if (aggregate && (query.GroupBy is null || !query.GroupBy.Any(group => group.Name.Text == projection.Column.Name.Text)))
                throw new DataverseSqlException($"Add '{projection.Column.Name.Text}' to GROUP BY or use an aggregate function.", projection.Column.Name.Offset);
            if (aggregate && type is "Memo" or "DateTime")
                throw new DataverseSqlException($"Grouping by {column.ColumnType} columns is not supported.", projection.Column.Name.Offset);
            output[i] = type == "MultiSelectPicklist"
                ? new(name.Text, type, SourceTable: query.SourceAt(query.SourceIndex(projection.Column.Qualifier)).Table.Text,
                    SourceName: column.LogicalName ?? projection.Column.Name.Text)
                : new(name.Text, type);
        }
        if (query.GroupBy is { } groupBy)
            foreach (var group in groupBy)
                if (!query.Columns.Any(column => column.Aggregate == SqlAggregateKind.None && column.Column.Name.Text == group.Name.Text))
                    throw new DataverseSqlException("Include every GROUP BY column in SELECT.", group.Name.Offset);

        var dates = await SqlDateFilters.LoadBehaviorsAsync(query, columns, metadataSession, token);
        Dictionary<string, string>? parameterTypes = null;
        var boundQuery = DataverseSqlCompiler.ResolveOrderAliases(boundColumns is null ? query : query with { Columns = boundColumns });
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
            int source = query.SourceIndex(predicate.Column.Qualifier);
            if (predicate.IsHierarchy && (source != 0 || type != "Uniqueidentifier" ||
                !string.Equals(metadata[0].PrimaryIdAttribute, predicate.Column.Name.Text, StringComparison.OrdinalIgnoreCase)))
                throw new DataverseSqlException("Hierarchy predicates require the primary ID column of the FROM table.", predicate.Column.Name.Offset);
            bound = BindPredicate(predicate, i, type, query.SourceAt(source).Table.Text, bound);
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
                if (predicate.IsHierarchy)
                    throw new DataverseSqlException("Hierarchy predicates are outside the supported EXISTS child filter scope.", predicate.Column.Name.Offset);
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
            if (predicate.IsHourRange && dates?.TryGetValue(table, out var behaviors) == true &&
                behaviors.TryGetValue(predicate.Column.Name.Text, out var behavior) && behavior == "DateOnly")
                throw new DataverseSqlException($"Hour-based predicates require a time component. '{predicate.Column.Name.Text}' is Date Only.",
                    predicate.Column.Name.Offset);
            if (predicate.CurrentUser != SqlCurrentUser.None && !SupportsCurrentUserColumn(predicate.CurrentUser, type))
            {
                var name = predicate.CurrentUser == SqlCurrentUser.UserId ? "IS_CURRENT_USER" : "IS_CURRENT_USER_OR_TEAM";
                var expected = predicate.CurrentUser == SqlCurrentUser.UserId ? "a Uniqueidentifier, Lookup, or Owner" : "an Owner";
                throw new DataverseSqlException($"{name} requires {expected} column. '{predicate.Column.Name.Text}' is {type}.",
                    predicate.Column.Name.Offset);
            }
            if (predicate.IsMultiChoice && type != "MultiSelectPicklist")
                throw new DataverseSqlException($"Choice predicates require a multi-select Choice column. '{predicate.Column.Name.Text}' is {type}.",
                    predicate.Column.Name.Offset);
            if (!predicate.IsMultiChoice && predicate.CurrentUser == SqlCurrentUser.None && !CanReturn(type) && !IsLookup(type))
                throw new DataverseSqlException($"Filtering on {type} columns is not supported.", predicate.Column.Name.Offset);
            if (IsLookup(type) && predicate.CurrentUser == SqlCurrentUser.None &&
                (predicate.ColumnOperand is not null || predicate.Operator is not ("null" or "not-null" or "eq" or "ne" or "in" or "not-in") || predicate.IsRangeBound))
                throw new DataverseSqlException($"Lookup column '{predicate.Column.Name.Text}' supports GUID equality, IN, and null checks.", predicate.Column.Name.Offset);
            SqlOperand[]? boundList = null;
            for (int j = 0; j < predicate.OperandCount; j++)
            {
                var operand = predicate.GetOperand(j);
                var resolved = BindOperand(predicate, operand,
                    predicate.IsMultiChoice ? "Integer" :
                    predicate.IsHourRange || predicate.RelativeDate is SqlRelativeDate.LastXDays or SqlRelativeDate.NextXDays or SqlRelativeDate.FiscalPeriodAndYear
                        ? "BigInt" : type, table);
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

        foreach (var sort in aggregate ? Array.Empty<SqlSort>() : boundQuery.Sort)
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
            bool guidType = type == "Uniqueidentifier" || IsLookup(type);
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
                if (type == "DateTime" && dateBehavior is null || type == "Boolean" && !scalarEquality ||
                    guidType && !equality && !predicate.IsHierarchy)
                    throw new DataverseSqlException($"The comparison is not supported for {type} column '{predicate.Column.Name.Text}'.", operand.Offset);
                var parameterType = dateBehavior ?? (guidType ? "Uniqueidentifier" : type switch { "Memo" => "String", "Picklist" or "State" or "Status" => "Integer", _ => type });
                parameterTypes ??= new(StringComparer.OrdinalIgnoreCase);
                if (!parameterTypes.TryAdd(parameter, parameterType) && parameterTypes[parameter] != parameterType)
                    throw new DataverseSqlException($"SQL parameter @{parameter} is used with incompatible column types.", operand.Offset);
                if (values is null) return operand;
                value = values[parameter];
                isString = guidType || type is "String" or "Memo" or "DateTime";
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
            if (predicate.IsHierarchy)
            {
                if (!isString || !Guid.TryParse(value, out var root))
                    throw new DataverseSqlException("A hierarchy predicate requires a valid root GUID.", operand.Offset);
                return new(root.ToString("D"), true, operand.Offset);
            }
            if (predicate.IsHourRange || predicate.RelativeDate is SqlRelativeDate.LastXDays or SqlRelativeDate.NextXDays)
            {
                if (isString || !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                    throw new DataverseSqlException($"The {(predicate.IsHourRange ? "hour" : "day")} count must be a signed 64-bit integer.", operand.Offset);
                return new(value, false, operand.Offset);
            }
            if (predicate.RelativeDate == SqlRelativeDate.FiscalPeriodAndYear)
            {
                if (isString || !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                    throw new DataverseSqlException("The fiscal period and year must be signed 64-bit integers.", operand.Offset);
                return new(value, false, operand.Offset);
            }
            if (predicate.IsMultiChoice)
            {
                if (isString || !int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                    throw new DataverseSqlException("Choice values must be signed 32-bit integers.", operand.Offset);
                return new(value, false, operand.Offset);
            }
            if (IsLookup(type))
            {
                if (!isString || !Guid.TryParse(value, out _))
                    throw new DataverseSqlException(operand.Parameter is { } lookupParameter
                        ? $"Supply a valid GUID for SQL parameter @{lookupParameter}."
                        : $"Lookup column '{predicate.Column.Name.Text}' requires a quoted GUID or parameter.", operand.Offset);
                return new(value, true, operand.Offset);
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

        DataverseColumnMetadata FindColumn(SqlColumn name)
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

    private static Dictionary<string, DataverseColumnMetadata> IndexColumns(DataverseTableMetadata metadata)
    {
        var columns = new Dictionary<string, DataverseColumnMetadata>(metadata.Columns.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var column in metadata.Columns)
            if (column.LogicalName is { } name && column.AttributeOf is null)
                columns.TryAdd(name, column);
        return columns;
    }

    private static bool HasLookup(DataverseTableMetadata root, DataverseTableMetadata linked,
        string referencingEntity, string referencingColumn, string referencedEntity, string referencedColumn)
    {
        return root.Relations.Any(Matches) || linked.Relations.Any(Matches);

        bool Matches(DataverseRelationshipMetadata relation) => relation.Kind != DataverseRelationshipKind.ManyToMany &&
            string.Equals(relation.ReferencingEntity, referencingEntity, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(relation.ReferencingAttribute, referencingColumn, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(relation.ReferencedEntity, referencedEntity, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(relation.ReferencedAttribute, referencedColumn, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetType(DataverseColumnMetadata column) => column.ColumnType.EndsWith("Type", StringComparison.Ordinal)
        ? column.ColumnType[..^4] : column.ColumnType;

    internal static bool IsLookup(string type) => type is "Lookup" or "Customer" or "Owner";

    private static bool CanReturn(string type) => type is "String" or "Memo" or "Uniqueidentifier" or "Integer" or "BigInt" or
        "Picklist" or "State" or "Status" or "Decimal" or "Money" or "Double" or "Boolean" or "DateTime";

    private static bool IsNumeric(string type) => type is "Integer" or "BigInt" or "Decimal" or "Money" or "Double";

    internal static bool SupportsAggregateOperand(SqlAggregateKind aggregate, string type) =>
        aggregate is SqlAggregateKind.None or SqlAggregateKind.CountColumn or SqlAggregateKind.CountDistinct || IsNumeric(type) ||
        aggregate is SqlAggregateKind.Min or SqlAggregateKind.Max && type == "DateTime";

    internal static bool SupportsCurrentUserColumn(SqlCurrentUser predicate, string type) => predicate switch
    {
        SqlCurrentUser.UserId => type is "Uniqueidentifier" or "Lookup" or "Owner",
        SqlCurrentUser.UserOrUserTeams => type == "Owner",
        _ => false
    };

    private static bool IsLogicalName(string? name) => !string.IsNullOrEmpty(name) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private sealed class DelegateMetadataSession(
        Func<string, CancellationToken, Task<DataverseTableMetadata>> loadMetadata,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths,
        CancellationToken token) : IDataverseMetadataSession
    {
        private static readonly IReadOnlyDictionary<string, string?> EmptyDateBehaviors =
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        private static readonly IReadOnlyDictionary<string, int?> EmptyStringLengths =
            new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);

        public Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true) =>
            throw new NotSupportedException("Table catalog access is unavailable for delegate-backed SQL metadata.");

        public Task<DataverseTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection) =>
            loadMetadata(logicalName, token);

        public Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(
            string logicalName, IReadOnlyCollection<string>? attributeNames = null) =>
            loadDateBehaviors?.Invoke(logicalName, token) ??
            Task.FromResult(EmptyDateBehaviors);

        public Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(
            string logicalName, IReadOnlyCollection<string>? attributeNames = null) =>
            loadStringLengths?.Invoke(logicalName, token) ??
            Task.FromResult(EmptyStringLengths);

        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(
            string table, string column, DataverseChoiceKind kind) =>
            Task.FromResult<IReadOnlyList<DataverseChoiceOption>>([]);

        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column) =>
            throw new NotSupportedException("Choice metadata is unavailable for delegate-backed SQL metadata.");

        public Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column) =>
            throw new NotSupportedException("Column details are unavailable for delegate-backed SQL metadata.");

        public Task<DataverseSdkMessageMetadata?> GetSdkMessageAsync(string name, DataverseSdkMessageProjection projection) =>
            throw new NotSupportedException("SDK message metadata is unavailable for delegate-backed SQL metadata.");

        public Task<DataverseCustomApiMetadata?> GetCustomApiAsync(Guid id) =>
            throw new NotSupportedException("Custom API metadata is unavailable for delegate-backed SQL metadata.");
    }
}
