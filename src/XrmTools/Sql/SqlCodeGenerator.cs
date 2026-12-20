#nullable enable
namespace XrmTools.Sql;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;

[Guid("B353797A-587C-4D05-B00E-E82A9CFA6566")]
internal sealed class SqlCodeGenerator : BaseCodeGeneratorWithSiteAsync
{
    internal const string Name = "XrmTools SQL Generator";
    internal const string Description = "Generates C# query methods from Dataverse SQL files.";

    public SqlCodeGenerator() { }

    private const string OutputExtension = ".g.cs";
    protected override string GetDefaultExtension() => OutputExtension;

    protected override async Task<byte[]?> GenerateCodeAsync(string inputFileName, string inputFileContent,
        string defaultNamespace, IVsGeneratorProgress generateProgress, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            SqlCodeGenerationPlan plan;
            if (string.Equals(Path.GetExtension(inputFileName), ".xsql", StringComparison.OrdinalIgnoreCase))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                var services = (IComponentModel?)Package.GetGlobalService(typeof(SComponentModel));
                var editor = services?.GetService<SqlEditor>() ?? throw new InvalidOperationException("The Dataverse SQL planner is unavailable.");
                plan = await editor.PrepareCodeAsync(inputFileContent, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                plan = new(DataverseSqlCompiler.Compile(inputFileContent), []);
            }
            return EncodeGeneratedSource(inputFileName, Render(plan, Path.GetFileNameWithoutExtension(inputFileName), defaultNamespace));
        }
        catch (Exception error) when (error is DataverseSqlException or CliBackendException or InvalidOperationException)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var (line, column) = GetPosition(inputFileContent, error is DataverseSqlException sqlError ? sqlError.Offset : 0);
            generateProgress.GeneratorError(0, 0, error.Message, line, column);
            // Replace old output, so a failed generation cannot leave a callable method for stale SQL.
            return EncodeGeneratedSource(inputFileName, "// Dataverse SQL code generation failed. See the Error List.\n");
        }
    }

    internal static byte[] EncodeGeneratedSource(string inputPath, string source)
    {
        var outputPath = Path.ChangeExtension(Path.GetFullPath(inputPath), OutputExtension);
        var lineEnding = ReadEditorConfig(outputPath) ?? ReadExistingLineEnding(outputPath) ?? "\r\n";
        var normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        return Encoding.UTF8.GetBytes(lineEnding == "\n" ? normalized : normalized.Replace("\n", lineEnding));
    }

    private static string? ReadEditorConfig(string outputPath)
    {
        var configs = new List<AnalyzerConfig>();
        for (var directory = new FileInfo(outputPath).Directory; directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, ".editorconfig");
            if (ReadOptionalFile(path) is not { } text) continue;
            configs.Add(AnalyzerConfig.Parse(text, path));
        }
        if (configs.Count == 0) return null;
        var options = AnalyzerConfigSet.Create(configs).GetOptionsForSourcePath(outputPath.Replace('\\', '/')).AnalyzerOptions;
        return options.TryGetValue("end_of_line", out var value) ? value.ToLowerInvariant() switch
        {
            "lf" => "\n",
            "crlf" => "\r\n",
            "cr" => "\r",
            _ => null
        } : null;
    }

    private static string? ReadExistingLineEnding(string outputPath)
    {
        if (ReadOptionalFile(outputPath) is not { } existing) return null;
        string? ending = null;
        for (int i = 0; i < existing.Length; i++)
        {
            string current;
            if (existing[i] == '\n') current = "\n";
            else if (existing[i] == '\r')
            {
                current = "\r";
                if (i + 1 < existing.Length && existing[i + 1] == '\n')
                {
                    current = "\r\n";
                    i++;
                }
            }
            else continue;
            if (ending is not null && ending != current) return null;
            ending = current;
        }
        return ending;
    }

    private static string? ReadOptionalFile(string path)
    {
        if (!File.Exists(path)) return null;
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string Render(SqlFetchXmlPlan plan, string queryName, string? targetNamespace) =>
        Render(new SqlCodeGenerationPlan(plan, []), queryName, targetNamespace);

    internal static string Render(SqlCodeGenerationPlan plan, string queryName, string? targetNamespace)
    {
        var method = "Query" + new string(queryName.Select(c => SyntaxFacts.IsIdentifierPartCharacter(c) ? c : '_').ToArray());
        var arguments = string.Concat(plan.Parameters.Select(parameter => $", {ParameterType(parameter.Type)} p_{parameter.Name}"));
        var hasParameters = plan.Parameters.Length != 0;
        var hasNamespace = !string.IsNullOrWhiteSpace(targetNamespace);
        if (hasNamespace && targetNamespace!.Split('.').Any(part =>
            !SyntaxFacts.IsValidIdentifier(part) || SyntaxFacts.GetKeywordKind(part) != SyntaxKind.None))
            throw new DataverseSqlException("The generated C# namespace is invalid.", 0);

        var code = new StringBuilder("""
            // <auto-generated />
            using System;
            using System.Collections.Generic;
            using System.Globalization;
            using System.Text;
            using System.Xml;
            using System.Xml.Linq;
            using Microsoft.Xrm.Sdk;
            using Microsoft.Xrm.Sdk.Query;

            """);
        if (hasNamespace) code.AppendLine($"namespace {targetNamespace}").AppendLine("{");
        code.AppendLine($$"""
            internal static partial class SqlQueries
            {
                public static IEnumerable<Entity> {{method}}(this IOrganizationService service{{arguments}})
                {
                    if (service == null) throw new ArgumentNullException(nameof(service));
                    const string fetchXml = {{SymbolDisplay.FormatLiteral(plan.Translation.FetchXml, quote: true)}};
            """);
        if (hasParameters)
        {
            code.AppendLine("""
                    var query = XElement.Parse(fetchXml, LoadOptions.PreserveWhitespace);
                    var conditions = new List<XElement>(query.Descendants("condition"));
                """);
            if (plan.Parameters.Any(parameter => parameter.ListValues is { Length: > 0 }))
                code.AppendLine("        var conditionValues = conditions.ConvertAll(condition => new List<XElement>(condition.Elements(\"value\")));");
            foreach (var parameter in plan.Parameters)
            {
                var name = "p_" + parameter.Name;
                var value = parameter.Type switch
                {
                    "String" => name,
                    "Boolean" => $"({name} ? \"1\" : \"0\")",
                    "Uniqueidentifier" => $"{name}.ToString(\"D\")",
                    "UserLocal" => $"{name}.UtcDateTime.ToString(\"O\", CultureInfo.InvariantCulture)",
                    "DateOnly" => $"{name}.ToString(\"yyyy-MM-dd\", CultureInfo.InvariantCulture)",
                    "TimeZoneIndependent" => $"{name}.ToString(\"O\", CultureInfo.InvariantCulture)",
                    _ => $"{name}.ToString(CultureInfo.InvariantCulture)"
                };
                if (parameter.Type == "String")
                    code.AppendLine($"        if ({name} == null) throw new ArgumentNullException(nameof({name}));");
                if (parameter.Type is "DateOnly" or "TimeZoneIndependent")
                    code.AppendLine($"        if ({name}.Kind != DateTimeKind.Unspecified) throw new ArgumentException(\"Supply a DateTime without a time zone.\", nameof({name}));");
                if (parameter.Type == "DateOnly")
                    code.AppendLine($"        if ({name}.TimeOfDay != TimeSpan.Zero) throw new ArgumentException(\"Supply a date with no time component.\", nameof({name}));");
                foreach (var index in parameter.Conditions)
                    code.AppendLine($"        conditions[{index}].SetAttributeValue(\"value\", {value});");
                if (parameter.ListValues is { } listValues)
                    foreach (var position in listValues)
                        code.AppendLine($"        conditionValues[{position.Condition}][{position.Index}].Value = {value};");
            }
        }
        if (plan.Translation.Limit.HasValue)
        {
            var xml = hasParameters ? "Serialize(query)" : "fetchXml";
            code.AppendLine($$"""
                    foreach (var row in service.RetrieveMultiple(new FetchExpression({{xml}})).Entities)
                        yield return row;
                """);
        }
        else
        {
            if (!hasParameters) code.AppendLine("        var query = XElement.Parse(fetchXml, LoadOptions.PreserveWhitespace);");
            var yieldRow = plan.Having is null ? "yield return row;" : "if (MatchesHaving(row)) yield return row;";
            if (plan.Translation.Window is { } window)
            {
                code.AppendLine($"        int skip = {window.Offset.ToString(CultureInfo.InvariantCulture)};");
                code.AppendLine($"        int remaining = {window.Fetch.ToString(CultureInfo.InvariantCulture)};");
                yieldRow = "if (skip > 0) { skip--; continue; } remaining--; yield return row; if (remaining == 0) yield break;";
            }
            var windowGuard = plan.Translation.Window is null ? "" :
                """if (string.IsNullOrEmpty(result.PagingCookie) && (cookie == null || result.MoreRecords) && count + result.Entities.Count >= 50000) throw new InvalidOperationException("Dataverse reached the simple paging limit without a paging cookie.");""";
            code.AppendLine($$"""
                    query.SetAttributeValue("count", 500);
                    var cookie = default(string);
                    long count = 0;
                    for (int page = 1; ; page = checked(page + 1))
                    {
                        query.SetAttributeValue("page", page.ToString(CultureInfo.InvariantCulture));
                        query.SetAttributeValue("paging-cookie", cookie);
                        var result = service.RetrieveMultiple(new FetchExpression(Serialize(query)));
                        {{windowGuard}}
                        foreach (var row in result.Entities)
                        {
                            count++;
                            {{yieldRow}}
                        }

                        var nextCookie = string.IsNullOrEmpty(result.PagingCookie) ? null : result.PagingCookie;
                        if (nextCookie == null && (cookie == null || result.MoreRecords) && count >= 50000)
                            throw new InvalidOperationException("Dataverse reached the simple paging limit without a paging cookie.");
                        if (!result.MoreRecords) yield break;
                        if (result.Entities.Count == 0 || nextCookie != null && nextCookie == cookie)
                            throw new InvalidOperationException("Dataverse did not advance to the next page.");
                        cookie = nextCookie;
                    }
                """);
        }
        if (plan.Having is { } having)
        {
            var predicates = new List<SqlHavingPlan>();
            string expression = RenderHavingExpression(having, predicates);
            code.AppendLine().AppendLine($"        bool MatchesHaving(Entity row) => {expression};");
            for (int i = 0; i < predicates.Count; i++) WriteHavingPredicate(code, plan, predicates[i], i);
        }
        if (hasParameters || !plan.Translation.Limit.HasValue)
            code.AppendLine("""

                    string Serialize(XElement element)
                    {
                        var text = new StringBuilder();
                        using (var writer = XmlWriter.Create(text, new XmlWriterSettings
                        {
                            OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize
                        }))
                            element.WriteTo(writer);
                        return text.ToString();
                    }
                """);
        code.AppendLine("    }").AppendLine("}");
        if (hasNamespace) code.AppendLine("}");
        return CSharpSyntaxTree.ParseText(code.ToString()).GetRoot()
            .NormalizeWhitespace(indentation: "    ", eol: "\n").ToFullString() + "\n";
    }

    private static string RenderHavingExpression(SqlHavingPlan filter, List<SqlHavingPlan> predicates)
    {
        if (filter.Terms is { } terms)
        {
            string connector = filter.Operator == "or" ? " || " : " && ";
            return "(" + string.Join(connector, terms.Select(term => RenderHavingExpression(term, predicates))) + ")";
        }
        int index = predicates.Count;
        predicates.Add(filter);
        return $"HavingPredicate{index}(row)";
    }

    private static void WriteHavingPredicate(StringBuilder code, SqlCodeGenerationPlan plan, SqlHavingPlan predicate, int index)
    {
        var alias = SymbolDisplay.FormatLiteral(predicate.Alias!, quote: true);
        code.AppendLine($$"""

                bool HavingPredicate{{index}}(Entity row)
                {
                    row.Attributes.TryGetValue({{alias}}, out var value);
                    if (value is AliasedValue aliased) value = aliased.Value;
            """);
        if (predicate.Operator is "null" or "not-null")
        {
            var test = predicate.Operator == "null" ? "==" : "!=";
            code.AppendLine($"            return value {test} null;");
        }
        else
        {
            string threshold = predicate.Parameter is { } parameter
                ? "p_" + plan.Parameters.First(item => string.Equals(item.Name, parameter, StringComparison.OrdinalIgnoreCase)).Name
                : predicate.Value!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m";
            var operation = predicate.Operator switch
            {
                "eq" => "==", "ne" => "!=", "lt" => "<", "le" => "<=", "gt" => ">", "ge" => ">=",
                _ => throw new InvalidOperationException("Unknown HAVING comparison.")
            };
            var conversion = predicate.FloatingPoint ? "ToDouble" : "ToDecimal";
            if (predicate.FloatingPoint) threshold = "(double)" + threshold;
            code.AppendLine($$"""
                        if (value == null) return false;
                        if (value is Money money) value = money.Value;
                        return Convert.{{conversion}}(value, CultureInfo.InvariantCulture).CompareTo({{threshold}}) {{operation}} 0;
                """);
        }
        code.AppendLine("        }");
    }

    private static string ParameterType(string type) => type switch
    {
        "String" => "string",
        "Integer" => "int",
        "BigInt" => "long",
        "Decimal" or "Double" or "Money" => "decimal",
        "Boolean" => "bool",
        "Uniqueidentifier" => "Guid",
        "UserLocal" => "DateTimeOffset",
        "DateOnly" or "TimeZoneIndependent" => "DateTime",
        _ => throw new InvalidOperationException($"Code generation does not support SQL parameters of type '{type}'.")
    };

    private static (uint Line, uint Column) GetPosition(string text, int offset)
    {
        uint line = 0, column = 0;
        for (var index = 0; index < offset; index++)
        {
            if (text[index] is '\r' or '\n')
            {
                if (text[index] == '\r' || index == 0 || text[index - 1] != '\r') line++;
                column = 0;
            }
            else column++;
        }
        return (line, column);
    }
}
