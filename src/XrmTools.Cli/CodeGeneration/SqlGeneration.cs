namespace XrmTools.CodeGeneration;

using XrmTools.Connections;
using XrmTools.Runtime.Metadata;
using XrmTools.Runtime.Sql;
using XrmTools.Sql;

public enum SqlGenerationMode
{
    Local,
    MetadataBound
}

public sealed class SqlGenerationInput
{
    internal SqlGenerationInput(string source, SqlSelect query, SqlGenerationMode mode, string[] tables)
        => (Source, Query, Mode, RequiredTables) = (source, query, mode, tables);

    internal string Source { get; }
    internal SqlSelect Query { get; }
    internal SqlGenerationMode Mode { get; }
    public IReadOnlyList<string> RequiredTables { get; }
}

public sealed class SqlGenerationModel
{
    internal SqlGenerationModel(SqlCodeGenerationPlan plan) => Plan = plan;
    internal SqlCodeGenerationPlan Plan { get; }
}

public static class SqlGeneration
{
    public static GenerationResult<SqlGenerationInput> Analyze(string source, SqlGenerationMode mode)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (mode is not (SqlGenerationMode.Local or SqlGenerationMode.MetadataBound))
            return GenerationResult<SqlGenerationInput>.Failure("sql.invalid_mode", "Unknown SQL generation mode.");
        try
        {
            var query = SqlPlanningService.ParseAndValidate(source);
            var requiresMetadata = mode == SqlGenerationMode.MetadataBound || query.Joins.Length != 0 ||
                query.Existences.Count != 0 || query.IsAggregate || query.Distinct ||
                query.Columns.Any(column => column.IsWildcard) || query.ParameterOperands().Any();
            var tables = !requiresMetadata ? [] :
                new[] { query.Table.Text }
                    .Concat(query.Joins.Select(join => join.Source.Table.Text))
                    .Concat(query.Existences.Select(exists => exists.Source.Table.Text))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return GenerationResult<SqlGenerationInput>.Success(new(source, query, mode, tables));
        }
        catch (DataverseSqlException error)
        {
            return GenerationResult<SqlGenerationInput>.Failure("sql.invalid", error.Message, error.Offset);
        }
    }

    public static async Task<GenerationResult<SqlGenerationModel>> PrepareAsync(
        SqlGenerationInput input, IDataverseMetadataSession? metadata = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        if (input.Mode == SqlGenerationMode.Local && input.RequiredTables.Count != 0)
            return GenerationResult<SqlGenerationModel>.Failure("sql.metadata_required",
                "This SQL query requires metadata-bound generation. Supply a metadata session for: " +
                string.Join(", ", input.RequiredTables) + ".");
        if (input.Mode == SqlGenerationMode.MetadataBound && metadata is null)
            return GenerationResult<SqlGenerationModel>.Failure("sql.metadata_required",
                "A metadata session is required for metadata-bound SQL generation.");
        try
        {
            var plan = input.Mode == SqlGenerationMode.Local
                ? new SqlCodeGenerationPlan(DataverseSqlCompiler.Compile(input.Source), [])
                : await SqlPlanningService.PrepareCodeAsync(input.Source, input.Query, metadata!, cancellationToken)
                    .ConfigureAwait(false);
            return GenerationResult<SqlGenerationModel>.Success(new(plan));
        }
        catch (DataverseSqlException error)
        {
            return GenerationResult<SqlGenerationModel>.Failure("sql.invalid", error.Message, error.Offset);
        }
        catch (Exception error) when (error is ConnectionException or HttpRequestException)
        {
            return GenerationResult<SqlGenerationModel>.Failure("sql.metadata_failed", error.Message);
        }
    }

    public static GenerationResult<string> Render(SqlGenerationModel model, string queryName, string? targetNamespace)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(queryName);
        try
        {
            return GenerationResult<string>.Success(SqlCodeRenderer.Render(model.Plan, queryName, targetNamespace));
        }
        catch (DataverseSqlException error)
        {
            return GenerationResult<string>.Failure("sql.invalid", error.Message, error.Offset);
        }
        catch (InvalidOperationException error)
        {
            return GenerationResult<string>.Failure("sql.render_failed", error.Message);
        }
    }
}
