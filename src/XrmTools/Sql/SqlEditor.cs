#nullable enable
namespace XrmTools.Sql;

using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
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
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.FetchXml.Margin;
using XrmTools.FetchXml.Model;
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
        var columns = plan.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToArray();
        var having = plan.TryGetProperty("having", out var filter) ? filter.Deserialize<SqlHavingPlan>(PlanJson) : null;
        return new(xml, pageSize, (fetchXml, ct) => transport.ReadSqlPageAsync(environment, entitySet, fetchXml, columns, ct),
            environmentName: environment.Name, having: having);
    }

    internal async Task<string> PreviewAsync(SqlEditorInput input, bool explain, CancellationToken token)
    {
        var (environment, result) = await PrepareAsync(input, token, formatFetchXml: !explain).ConfigureAwait(false);
        if (!explain)
            return result.GetProperty("sqlPlan").GetProperty("translation").GetProperty("fetchXml").GetString()!;
        var plan = result.GetProperty("sqlExplanation");
        var operators = plan.GetProperty("operators").EnumerateArray().Select(operation =>
            $"  {operation.GetProperty("id").GetInt32()}. {operation.GetProperty("kind").GetString()} ({operation.GetProperty("location").GetString()})" +
            (operation.TryGetProperty("delegated", out var delegated)
                ? " — " + string.Join(", ", delegated.EnumerateArray().Select(item => item.GetString())) : ""));
        var description = $"Planned execution in {environment.Name}\r\n\r\n" + string.Join("\r\n", operators);
        if (result.GetProperty("sqlPlan").TryGetProperty("having", out var filter) &&
            filter.Deserialize<SqlHavingPlan>(PlanJson) is { } having)
            description += "\r\n\r\nHAVING " + DescribeHaving(having);
        return description;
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
            environment = environment.Name,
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
        documents.TryGetTextDocument(view.TextDataModel.DocumentBuffer, out var document);
        var margin = view.Properties.GetOrCreateSingletonProperty(() =>
            new BrowserMargin(view, document?.FilePath, editor.StartAsync, editor.PreviewAsync));
        return new EditorMarginHost(margin.Placement, name, isRight);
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
