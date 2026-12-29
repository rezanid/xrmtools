#nullable enable
namespace XrmTools.Sql;

using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Microsoft.VisualStudio.Shell;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.FetchXml.Margin;
using XrmTools.FetchXml.Model;
using XrmTools.Options;
using XrmTools.Shell.Controls;
using XrmTools.WebApi;

internal readonly record struct SqlEditorInput(string Text, int LineOffset = 0, int CharacterOffset = 0);

[Export]
[method: ImportingConstructor]
internal sealed class SqlEditor(IEnvironmentSelection environments, CliBackendClient backend, CliWebApiTransport transport)
{
    private static readonly JsonSerializerOptions PlanJson = new() { PropertyNameCaseInsensitive = true };

    internal async Task<SqlCodeGenerationPlan> PrepareCodeAsync(string source, CancellationToken token)
    {
        var (_, result) = await PrepareAsync(new(source), token, generateCode: true).ConfigureAwait(false);
        return result.GetProperty("sqlCodePlan").Deserialize<SqlCodeGenerationPlan>(PlanJson)
            ?? throw new InvalidOperationException("The SQL backend did not return a code generation plan.");
    }

    internal async Task<FetchXmlRun> StartAsync(SqlEditorInput input, int pageSize, CancellationToken token)
    {
        var (environment, result) = await PrepareAsync(input, token).ConfigureAwait(false);
        var plan = result.GetProperty("sqlPlan");
        var xml = plan.GetProperty("translation").GetProperty("fetchXml").GetString()!;
        var entitySet = plan.GetProperty("entitySet").GetString()!;
        var columns = plan.GetProperty("columns").EnumerateArray().Select(c => c.Clone()).ToArray();
        var having = plan.TryGetProperty("having", out var filter) ? filter.Deserialize<SqlHavingPlan>(PlanJson) : null;
        var translation = plan.GetProperty("translation");
        var window = translation.TryGetProperty("window", out var windowElement)
            ? windowElement.Deserialize<SqlWindow>(PlanJson) : null;
        return new(xml, pageSize, (fetchXml, ct) => transport.ReadSqlPageAsync(environment, entitySet, fetchXml, columns, ct),
            environmentName: environment.Name, having: having, window: window);
    }

    internal async Task<string> PreviewAsync(SqlEditorInput input, bool explain, CancellationToken token)
    {
        var (environment, result) = await PrepareAsync(input, token, formatFetchXml: !explain).ConfigureAwait(false);
        if (!explain)
        {
            var translation = result.GetProperty("sqlPlan").GetProperty("translation");
            var xml = translation.GetProperty("fetchXml").GetString()!;
            if (!translation.TryGetProperty("window", out var windowValue) || windowValue.ValueKind != JsonValueKind.Object)
                return xml;
            var document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
            int pageSize = FetchXmlOptions.Instance.PageSize;
            document.Root!.SetAttributeValue("count", pageSize > 0 ? pageSize : FetchXmlRun.DefaultPageSize);
            document.Root.SetAttributeValue("page", 1);
            return document.ToString();
        }
        var plan = result.GetProperty("sqlExplanation");
        var operators = plan.GetProperty("operators").EnumerateArray().Select(operation =>
            $"  {operation.GetProperty("id").GetInt32()}. {operation.GetProperty("kind").GetString()} ({operation.GetProperty("location").GetString()})" +
            (operation.TryGetProperty("delegated", out var delegated)
                ? " — " + string.Join(", ", delegated.EnumerateArray().Select(item => item.GetString())) : ""));
        var description = $"Planned execution in {environment.Name}\r\n\r\n" + string.Join("\r\n", operators);
        if (plan.TryGetProperty("window", out var window) && window.ValueKind == JsonValueKind.Object)
            description += $"\r\n\r\nClient-side window: skip {window.GetProperty("offset").GetInt32()} rows, " +
                $"fetch {window.GetProperty("fetch").GetInt32()} rows.\r\nEffective order: " +
                string.Join(", ", plan.GetProperty("effectiveOrder").EnumerateArray().Select(item => item.GetString()));
        if (plan.TryGetProperty("wildcard", out var wildcard))
        {
            AppendWildcard(wildcard);
        }
        if (plan.TryGetProperty("wildcards", out var wildcards))
            foreach (var item in wildcards.EnumerateArray()) AppendWildcard(item);
        if (result.GetProperty("sqlPlan").TryGetProperty("having", out var filter) &&
            filter.Deserialize<SqlHavingPlan>(PlanJson) is { } having)
            description += "\r\n\r\nHAVING " + DescribeHaving(having);
        return description;

        void AppendWildcard(JsonElement item)
        {
            var source = item.TryGetProperty("source", out var qualifier) ? $" ({qualifier.GetString()})" : "";
            description += $"\r\n\r\nWildcard selected{source}:\r\n  " +
                string.Join(", ", item.GetProperty("selected").EnumerateArray().Select(column => column.GetString()));
            var excluded = item.GetProperty("excluded").EnumerateArray().Select(column =>
                $"  {column.GetProperty("column").GetString()}: {column.GetProperty("reason").GetString()}").ToArray();
            if (excluded.Length != 0) description += $"\r\n\r\nWildcard excluded{source}:\r\n" + string.Join("\r\n", excluded);
        }
    }

    private static string DescribeHaving(SqlHavingPlan filter)
    {
        if (filter.Terms is { } terms)
            return "(" + string.Join(filter.Operator == "or" ? " OR " : " AND ", terms.Select(DescribeHaving)) + ")";

        var comparison = filter.Operator switch
        {
            "eq" => "=", "ne" => "<>", "lt" => "<", "le" => "<=", "gt" => ">", "ge" => ">=",
            "null" => "IS NULL", "not-null" => "IS NOT NULL",
            _ => throw new InvalidOperationException("Unknown HAVING comparison.")
        };
        var value = filter.Value is decimal number ? " " + number.ToString(CultureInfo.InvariantCulture) : "";
        return $"[{filter.Alias}] {comparison}{value}";
    }

    private async Task<(DataverseEnvironment Environment, JsonElement Result)> PrepareAsync(SqlEditorInput input, CancellationToken token,
        bool generateCode = false, bool formatFetchXml = false)
    {
        var selected = await environments.GetSelectedEnvironmentAsync();
        if (selected is not { IsValid: true, BaseServiceUrl: { } serviceUrl })
            throw new InvalidOperationException("Select a Dataverse environment to plan this SQL query.");
        var environment = selected with { };
        var parameters = generateCode ? null : await PromptForParametersAsync(input.Text, token).ConfigureAwait(false);
        var result = await backend.CallAsync("sql.plan", new
        {
            profileId = CliDataverseConnection.RequireProfileId(environment),
            organizationUrl = serviceUrl.GetLeftPart(UriPartial.Authority),
            sql = input.Text,
            sqlLineOffset = input.LineOffset,
            sqlCharacterOffset = input.CharacterOffset,
            sqlParameters = parameters,
            sqlCodeGeneration = generateCode,
            sqlFormatFetchXml = formatFetchXml
        }, token).ConfigureAwait(false);
        return (environment, result);
    }

    private static async Task<Dictionary<string, string>?> PromptForParametersAsync(string source, CancellationToken token)
    {
        if (source.IndexOf('@') < 0) return null;
        var names = await Task.Run(() =>
        {
            var analysis = DataverseSqlCompiler.Analyze(source);
            return analysis.Query?.ParameterOperands().Select(operand => operand.Parameter!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }, token).ConfigureAwait(false);
        if (names is not { Length: > 0 }) return null;

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        var fields = names.Select(name => new FetchParameter { Name = "@" + name }).ToArray();
        var dialog = new FetchXmlParameterDialog(fields, "Dataverse SQL Parameters", "Continue");
        if (dialog.ShowModal() != true) throw new OperationCanceledException(token);
        token.ThrowIfCancellationRequested();
        return dialog.GetOverrides(includeUnchanged: true).ToDictionary(
            pair => pair.Key.Name.Substring(1), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }
}

[Export(typeof(IWpfTextViewMarginProvider))]
[Name(nameof(SqlResultsMarginProvider))]
[Order(After = PredefinedMarginNames.BottomControl)]
[MarginContainer(PredefinedMarginNames.Bottom)]
[ContentType(SqlContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
[method:ImportingConstructor]
internal sealed class SqlResultsMarginProvider(SqlEditor editor, ITextDocumentFactoryService documents) : IWpfTextViewMarginProvider
{
    public IWpfTextViewMargin? CreateMargin(IWpfTextViewHost host, IWpfTextViewMargin marginContainer) =>
        Create(host.TextView, editor, documents, nameof(SqlResultsMarginProvider), isRight: false);

    internal static IWpfTextViewMargin? Create(IWpfTextView view, SqlEditor editor, ITextDocumentFactoryService documents,
        string name, bool isRight)
    {
        if (!view.Roles.Contains(PredefinedTextViewRoles.Editable)) return null;
        var margin = GetOrCreateMargin(view, editor, documents);
        return new EditorMarginHost(margin.Placement, name, isRight);
    }

    internal static BrowserMargin GetOrCreateMargin(ITextView view, SqlEditor editor, ITextDocumentFactoryService documents)
    {
        documents.TryGetTextDocument(view.TextDataModel.DocumentBuffer, out var document);
        return view.Properties.GetOrCreateSingletonProperty(() =>
            new BrowserMargin(view, document, editor.StartAsync, editor.PreviewAsync));
    }
}

[Export(typeof(IWpfTextViewMarginProvider))]
[Name(nameof(SqlRightResultsMarginProvider))]
[Order(After = PredefinedMarginNames.RightControl)]
[MarginContainer(PredefinedMarginNames.Right)]
[ContentType(SqlContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
[method: ImportingConstructor]
internal sealed class SqlRightResultsMarginProvider(SqlEditor editor, ITextDocumentFactoryService documents) : IWpfTextViewMarginProvider
{
    public IWpfTextViewMargin? CreateMargin(IWpfTextViewHost host, IWpfTextViewMargin marginContainer) =>
        SqlResultsMarginProvider.Create(host.TextView, editor, documents, nameof(SqlRightResultsMarginProvider), isRight: true);
}

[Export(typeof(IViewTaggerProvider))]
[ContentType(SqlContentType.Name)]
[TagType(typeof(InterLineAdornmentTag)), TextViewRole(PredefinedTextViewRoles.Document)]
[method: ImportingConstructor]
internal sealed class SqlActionProvider(SqlEditor editor, ITextDocumentFactoryService documents) : IViewTaggerProvider
{
    public ITagger<T>? CreateTagger<T>(ITextView view, ITextBuffer buffer) where T : ITag
    {
        if (view.TextBuffer != buffer || view is not IWpfTextView ||
            !view.Roles.Contains(PredefinedTextViewRoles.Editable)) return null;
        var margin = SqlResultsMarginProvider.GetOrCreateMargin(view, editor, documents);
        return view.Properties.GetOrCreateSingletonProperty(() => new EditorQueryActionTagger(
            view, margin, FindActionPosition,
            "Execute the SQL document or selection using the selected Xrm Tools environment.")) as ITagger<T>;
    }

    internal static int? FindActionPosition(string text)
    {
        foreach (var span in DataverseSqlCompiler.Classify(text))
        {
            if (span.Color == SqlColor.Comment) continue;
            return span.Color == SqlColor.Keyword && span.Length == 6 &&
                string.Compare(text, span.Offset, "SELECT", 0, 6, StringComparison.OrdinalIgnoreCase) == 0
                ? span.Offset : null;
        }
        return null;
    }
}
